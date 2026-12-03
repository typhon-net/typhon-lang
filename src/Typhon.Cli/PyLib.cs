// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Typhon.Cli;

/// <summary>
/// "#:pylib" (opt-in): a module the program imports that neither the program's folder nor Typhon's runtime has is compiled
/// from CPython's standard library source, with the program, so its functions are typed by the program's
/// calls. "#:pylib DIR" names the Lib folder; without it, TYPHON_PYLIB or the stdlib of the python3 on the PATH.
/// </summary>
internal static class PyLib
{
    static readonly Regex Directive = new(@"^#:pylib(?:[ \t]+(?<dir>[^\r\n]*?))?[ \t]*\r?$", RegexOptions.Multiline);

    static readonly Regex SourceDirective = new(@"^#:pylib-source[ \t]+(?<names>[A-Za-z_][A-Za-z_0-9.]*(?:[, \t]+[A-Za-z_][A-Za-z_0-9.]*)*)[ \t]*\r?$",
        RegexOptions.Multiline);

    public static IEnumerable<string> SelectedSources(string source) =>
        SourceDirective.Matches(source).SelectMany(match => match.Groups["names"].Value
            .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));

    // Installed Python packages whose provider depends on another Python source module.
    // The managed adapters can cover the public API without sharing these source contracts.
    public static IReadOnlyDictionary<string, string[]> InstalledPackageSourceDependencies { get; } =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["pathlib"] = ["glob"],
        };

    /// <summary>The typing-only modules (Typhon's compiler handles their names itself): never compiled from Lib.</summary>
    static readonly HashSet<string> TypingOnly = new() { "typing", "enum", "__future__", "collections.abc", "typing_extensions" };

    /// <summary>Does the source ask for #:pylib; the folder it gives (or null), relative to the source's folder.</summary>
    public static bool Requested(string source, string sourceDir, out string? dir)
    {
        dir = null;
        var m = Directive.Match(source);
        if (!m.Success) return false;
        string given = m.Groups["dir"].Value.Trim();
        if (given.Length > 0) dir = Path.GetFullPath(Path.Combine(sourceDir, given));
        return true;
    }

    /// <summary>The caller's explicit library root, or null when the caller uses default discovery.</summary>
    public static string? GetConfiguredRoot()
    {
        if (Environment.GetEnvironmentVariable("TYPHON_PYLIB") is not { Length: > 0 } root) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // An invalid explicit root still disables default discovery.
            return "";
        }
    }

    static string? _discovered;
    static bool _searched;

    /// <summary>The Lib folder: the one given, TYPHON_PYLIB, or that of the python3 (python on Windows) on the PATH; null if none.</summary>
    public static string? Resolve(string? given, string? configuredRoot)
    {
        if (given != null) return Directory.Exists(given) ? given : null;
        if (configuredRoot != null) return Directory.Exists(configuredRoot) ? configuredRoot : null;
        lock (Directive)
        {
            if (_searched) return _discovered;
            _searched = true;
            foreach (var exe in OperatingSystem.IsWindows() ? new[] { "python", "py" } : new[] { "python3", "python" })
            {
                try
                {
                    var psi = new ProcessStartInfo(exe, new[] { "-c", "import sysconfig; print(sysconfig.get_path('stdlib'))" })
                        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                    using var p = Process.Start(psi)!;
                    string path = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit(10_000);
                    if (p.ExitCode == 0 && Directory.Exists(path)) return _discovered = path;
                }
                catch (Exception) { /* not installed */ }
            }
            return null;
        }
    }

    static readonly Lazy<Assembly?> Runtime = new(() =>
    {
        try { return Assembly.Load(new AssemblyName("Typhon.Runtime")); } catch (Exception) { return null; }
    });

    /// <summary>Is the module one Typhon provides itself (a runtime module, a typing-only one)? Those are never taken from Lib.</summary>
    public static bool ProvidedByTyphon(string module, bool bigInts, bool sourceRequested)
    {
        // Compile the Lib implementations that use Typhon's runtime primitives.
        if (sourceRequested || module is "timeit" or "copyreg" or "csv" or "hashlib" or "hmac" or "traceback" or "codeop") return false;
        // urllib.parse imports ipaddress, whose IPv6 constants require Python's wide integers.
        if (bigInts && module is ("urllib" or "urllib.parse")) return false;
        if (TypingOnly.Contains(module)) return true;
        // With #:pylib, use the source doctest module to discover and execute examples.
        return module.Split('.')[0] != "doctest" && RuntimeModule(module) != null;
    }

    static Type? RuntimeModule(string module)
    {
        if (module == "_collections_abc") module = "collections.abc";
        if (module == "_ast") module = "ast";
        string[] parts = module.Split('.');
        string name = "Typhon.Stdlib." + parts[0];
        var assembly = Runtime.Value;
        Type? type = assembly?.GetType(name) ?? assembly?.GetType(name + "_");
        const BindingFlags nested = BindingFlags.Public | BindingFlags.NonPublic;
        for (int i = 1; i < parts.Length && type != null; i++)
            type = type.GetNestedType(parts[i], nested) ?? type.GetNestedType(parts[i] + "_", nested);
        return type;
    }

    /// <summary>Runtime package attributes take precedence unless the child module's source was explicitly requested.</summary>
    public static bool ProvidesExport(string module, string member, bool sourceRequested)
    {
        Type? child = RuntimeModule(module + "." + member);
        if (sourceRequested && child is { IsAbstract: true, IsSealed: true }) return false;
        return child != null ||
            RuntimeModule(module)?.GetMember(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Length > 0;
    }

    /// <summary>Python's search order for a source-only package or module under this root.</summary>
    public static IEnumerable<(string Path, bool Package)> SourceCandidates(string root, string module, string extension = ".py")
    {
        string path = Path.Combine(root, module.Replace('.', Path.DirectorySeparatorChar));
        yield return (Path.GetFullPath(Path.Combine(path, "__init__" + extension)), true);
        yield return (Path.GetFullPath(path + extension), false);
        // CPython exposes this package member from a separate bootstrap module.
        if (module == "collections.abc" && extension == ".py")
            yield return (Path.GetFullPath(Path.Combine(root, "_collections_abc.py")), false);
    }
}
