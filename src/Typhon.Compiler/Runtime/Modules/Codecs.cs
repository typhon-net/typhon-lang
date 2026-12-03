// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Buffers;
    using System.Collections.Concurrent;
    using System.Globalization;
    using System.IO;
    using System.Runtime.CompilerServices;
    using System.Text;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        readonly struct RegistryEntry(object visible, CodecInfo? native)
        {
            internal readonly object Visible = visible;
            internal readonly CodecInfo? Native = native;
            internal static RegistryEntry Managed(CodecInfo value) => new(value, value);
        }

        sealed class SearchRegistry(object[] functions, ConcurrentDictionary<string, RegistryEntry>? cache = null)
        {
            internal readonly object[] Functions = functions;
            internal readonly ConcurrentDictionary<string, RegistryEntry> Cache = cache ?? new(StringComparer.Ordinal);
        }

        sealed class ProgramRegistry
        {
            internal readonly object SearchGate = new();
            internal volatile SearchRegistry Search = new([]);
            internal Func<object>? Utf8Provider;
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Reflection.Assembly, ProgramRegistry> ProgramRegistries = new();
        static readonly System.Threading.AsyncLocal<ProgramRegistry?> CurrentProgram = new();
        static readonly ProgramRegistry DefaultProgram = new();
        static ProgramRegistry? EmbeddedProgram;
        static ProgramRegistry Registry => CurrentProgram.Value ?? EmbeddedProgram ?? DefaultProgram;

        internal static void RegisterSourceUtf8(System.Reflection.Assembly assembly, Func<object> provider)
        {
            var registry = ProgramRegistries.GetValue(assembly, static _ => new ProgramRegistry());
            registry.Utf8Provider = provider;
            // Embedded libraries can be called without a generated Main.
            if (assembly == typeof(codecs).Assembly) EmbeddedProgram = registry;
        }

        internal static IDisposable EnterProgram(System.Reflection.Assembly assembly)
        {
            var previous = CurrentProgram.Value;
            CurrentProgram.Value = ProgramRegistries.GetValue(assembly, static _ => new ProgramRegistry());
            return new ProgramScope(previous);
        }

        sealed class ProgramScope(ProgramRegistry? previous) : IDisposable
        {
            public void Dispose() => CurrentProgram.Value = previous;
        }

        static RegistryEntry Utf8Descriptor()
        {
            var provider = Registry.Utf8Provider;
            if (provider == null) return RegistryEntry.Managed(encodings.utf_8.CreateDescriptor("utf-8"));
            object descriptor = provider();
            if (descriptor is CodecInfo native)
            {
                native.SetNativeIdentifier("utf-8");
                return RegistryEntry.Managed(native);
            }
            // Source codecs supplies its own CodecInfo. Keep that actual object
            // public; the independent native descriptor only serves typed paths.
            return new RegistryEntry(descriptor, new CodecInfo("utf-8"));
        }
        static readonly SearchValues<char> RegistryKeyChanges = SearchValues.Create(" ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        static readonly SearchValues<char> StandardKeyCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789._");
        const int CachedNameLengthLimit = 64;

        [ThreadStatic] static (string Input, string Key)? _lastNormalizedName;

        public static readonly PyBytes BOM_UTF8 = new([0xef, 0xbb, 0xbf]);
        public static readonly PyBytes BOM_UTF16_LE = new([0xff, 0xfe]);
        public static readonly PyBytes BOM_UTF16_BE = new([0xfe, 0xff]);
        public static readonly PyBytes BOM_UTF32_LE = new([0xff, 0xfe, 0x00, 0x00]);
        public static readonly PyBytes BOM_UTF32_BE = new([0x00, 0x00, 0xfe, 0xff]);
        public static readonly PyBytes BOM_UTF16 = BitConverter.IsLittleEndian ? BOM_UTF16_LE : BOM_UTF16_BE;
        public static readonly PyBytes BOM_UTF32 = BitConverter.IsLittleEndian ? BOM_UTF32_LE : BOM_UTF32_BE;
        public static readonly PyBytes BOM = BOM_UTF16;
        public static readonly PyBytes BOM_LE = BOM_UTF16_LE, BOM32_LE = BOM_UTF16_LE;
        public static readonly PyBytes BOM_BE = BOM_UTF16_BE, BOM32_BE = BOM_UTF16_BE;
        public static readonly PyBytes BOM64_LE = BOM_UTF32_LE, BOM64_BE = BOM_UTF32_BE;

        public static PyBytes encode(string obj, string encoding = "utf-8", string errors = "strict")
        {
            var entry = LookupEntry(encoding);
            return entry.Native?.EncodeValue(obj, errors) ?? InvokeRegisteredCodec<PyBytes>(entry, 0, obj, errors, "encoder");
        }

        public static string decode(object obj, string encoding = "utf-8", string errors = "strict")
        {
            var entry = LookupEntry(encoding);
            return entry.Native is CodecInfo native ? native.DecodeValue(obj, errors).Item1
                : InvokeRegisteredCodec<string>(entry, 1, obj, errors, "decoder");
        }

        static T InvokeRegisteredCodec<T>(RegistryEntry entry, int slot, object input, string errors, string operation)
        {
            var descriptor = (ITuple)entry.Visible;
            if ((object?)Builtins.__invoke(descriptor[slot], [input, errors]) is not ITuple { Length: 2 } result)
                throw new InvalidCastException($"codec {operation} must return a tuple (object, integer)");
            return result[0] is T value ? value :
                throw new InvalidCastException($"registered codec {operation} result does not match the typed codec API");
        }

        static RegistryEntry LookupEntry(string encoding)
        {
            SearchRegistry search = Registry.Search;
            string key = RegistryKey(encoding);
            if (search.Functions.Length == 0)
                return search.Cache.GetOrAdd(key, static (normalized, requested) => ResolveCodec(normalized, requested, []), encoding);
            if (search.Cache.TryGetValue(key, out var cached)) return cached;

            // Invoke application callbacks outside the mutation lock. A lookup started before
            // unregister can finish on the old snapshot without populating the new cache.
            return search.Cache.GetOrAdd(key, ResolveCodec(key, encoding, search.Functions));
        }

        public static void register([PyPositionalOnly] object? search_function)
        {
            if (!Builtins.callable(search_function)) throw new InvalidCastException("argument must be callable");
            ProgramRegistry program = Registry;
            lock (program.SearchGate)
            {
                var previous = program.Search;
                program.Search = new SearchRegistry([.. previous.Functions, search_function!], previous.Cache);
            }
        }

        public static void unregister([PyPositionalOnly] object? search_function)
        {
            ProgramRegistry program = Registry;
            lock (program.SearchGate)
            {
                var functions = program.Search.Functions;
                int index = Array.FindIndex(functions, function => ReferenceEquals(function, search_function));
                if (index >= 0)
                    program.Search = new SearchRegistry([.. functions.AsSpan(0, index), .. functions.AsSpan(index + 1)]);
            }
        }

        public static dynamic lookup(string encoding) => LookupEntry(encoding).Visible;

        public static dynamic getincrementaldecoder(string encoding) =>
            IncrementalDecoderSlot(LookupEntry(encoding), encoding);

        static object IncrementalDecoderSlot(RegistryEntry entry, string encoding) =>
            (entry.Visible is CodecInfo info ? (object?)info.incrementaldecoder :
                (object?)Builtins.getattr(entry.Visible, "incrementaldecoder")) ?? throw new LookupError(encoding);

        public static dynamic getincrementalencoder(string encoding) =>
            IncrementalEncoderSlot(LookupEntry(encoding), encoding);

        static object IncrementalEncoderSlot(RegistryEntry entry, string encoding) =>
            (entry.Visible is CodecInfo info ? (object?)info.incrementalencoder :
                (object?)Builtins.getattr(entry.Visible, "incrementalencoder")) ?? throw new LookupError(encoding);

        public static dynamic? getreader(string encoding)
        {
            object visible = LookupEntry(encoding).Visible;
            return visible is CodecInfo info ? (object?)info.streamreader : (object?)Builtins.getattr(visible, "streamreader");
        }

        public static dynamic? getwriter(string encoding)
        {
            object visible = LookupEntry(encoding).Visible;
            return visible is CodecInfo info ? (object?)info.streamwriter : (object?)Builtins.getattr(visible, "streamwriter");
        }

        // Only the original Unicode slot is equivalent to the typed implementation.
        static IncrementalDecoderFactory? NativeIncrementalDecoder(RegistryEntry entry, object visibleSlot)
        {
            var factory = entry.Native?.StandardIncrementalDecoder;
            return ReferenceEquals(visibleSlot, factory) ||
                (ReferenceEquals(factory, Utf8DecoderFactory) &&
                    ReferenceEquals(visibleSlot, typeof(encodings.utf_8.IncrementalDecoder))) ? factory : null;
        }

        static IncrementalEncoderFactory? NativeIncrementalEncoder(RegistryEntry entry, object visibleSlot)
        {
            var factory = entry.Native?.StandardIncrementalEncoder;
            return ReferenceEquals(visibleSlot, factory) ||
                (ReferenceEquals(factory, Utf8EncoderFactory) &&
                    ReferenceEquals(visibleSlot, typeof(encodings.utf_8.IncrementalEncoder))) ? factory : null;
        }

        static string RegistryKey(string encoding)
        {
            if (!encoding.AsSpan().ContainsAny(RegistryKeyChanges)) return encoding;
            return string.Create(encoding.Length, encoding, static (destination, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                {
                    char character = source[i];
                    destination[i] = character switch
                    {
                        ' ' => '-',
                        >= 'A' and <= 'Z' => char.ToLowerInvariant(character),
                        _ => character,
                    };
                }
            });
        }

        static RegistryEntry ResolveCodec(string key, string requested, object[] searches)
        {
            if (requested.Contains('\0')) throw new ArgumentException("embedded null character");

            // The registry key preserves underscores and repeated punctuation. Only the standard
            // search normalizes those spellings when it resolves a module through the alias table.
            encodings.WarnIfNonAsciiEncodingName(key);
            string normalized = StandardSearchKey(key);
            if (StandardAlias(normalized) is string alias && StandardCodec(alias) is RegistryEntry aliased)
                return aliased;
            if (StandardCodec(normalized) is RegistryEntry standard) return standard;

            foreach (object search in searches)
            {
                object? result = Builtins.__invoke(search, [key]);
                if (result == null) continue;
                if (result is not ITuple { Length: 4 })
                    throw new InvalidCastException("codec search functions must return 4-tuples");
                return new RegistryEntry(result, null);
            }

            try
            {
                if (IsIdna(requested)) return RegistryEntry.Managed(new CodecInfo("idna"));
                string fallback = requested.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
                var codec = ByteOps.EncodingOf(fallback, "strict");
                // A provider-only name still selects its framework encoding even when its
                // WebName is also the name of a managed Python codec.
                if (codec.CodePage == 932) return RegistryEntry.Managed(new CodecInfo(codec.WebName, fallback));
                return RegistryEntry.Managed(new CodecInfo(codec.WebName == "us-ascii" ? "ascii" : codec.WebName));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            {
                throw new LookupError($"unknown encoding: {requested}");
            }
        }

        static string StandardSearchKey(string name)
        {
            if (_lastNormalizedName is { } cached && name == cached.Input) return cached.Key;

            var characters = name.AsSpan();
            if (characters.IsEmpty || (characters[0] != '_' && characters[^1] != '_' &&
                !characters.ContainsAnyExcept(StandardKeyCharacters) && !characters.Contains("__", StringComparison.Ordinal)))
                return name;

            string key = encodings.NormalizeEncodingKey(RegistryKey(name));
            // Retain one short spelling and its deterministic normalization per thread.
            if (name.Length <= CachedNameLengthLimit) _lastNormalizedName = (name, key);
            return key;
        }

        static string? StandardAlias(string normalized)
        {
            var aliases = encodings.aliases_.aliases;
            return (aliases.TryGetValue(normalized, out var alias) ||
                    (normalized.Contains('.') && aliases.TryGetValue(normalized.Replace('.', '_'), out alias)))
                ? alias : null;
        }

        // Reuse the standard Python alias table without changing other codec selection.
        internal static bool IsStandardAsciiAlias(string encoding)
        {
            if (encoding.Contains('\0')) return false;
            string normalized = StandardSearchKey(RegistryKey(encoding));
            return (StandardAlias(normalized) ?? normalized) == "ascii";
        }

        internal static JapaneseCodePage? ResolveJapaneseCodec(string encoding)
        {
            if (encoding.Contains('\0')) return null;
            string normalized = StandardSearchKey(encoding);
            var codec = (StandardAlias(normalized) ?? normalized) switch
            {
                "cp932" => JapaneseCodePage.Cp932,
                "shift_jis" => JapaneseCodePage.ShiftJis,
                _ => null,
            };
            if (codec != null) encodings.WarnIfNonAsciiEncodingName(encoding);
            return codec;
        }

        // Only expose standard aliases for codecs with an existing backing implementation.
        static RegistryEntry? StandardCodec(string module) => module switch
        {
            "ascii" => RegistryEntry.Managed(new CodecInfo("ascii")),
            "cp437" => RegistryEntry.Managed(new CodecInfo("cp437")),
            "cp1252" => RegistryEntry.Managed(new CodecInfo("cp1252")),
            "cp932" => RegistryEntry.Managed(new CodecInfo("cp932")
            {
                incrementalencoder = typeof(JapaneseIncrementalFactories.Cp932.IncrementalEncoder),
                incrementaldecoder = typeof(JapaneseIncrementalFactories.Cp932.IncrementalDecoder),
            }),
            "shift_jis" => RegistryEntry.Managed(new CodecInfo("shift_jis")
            {
                incrementalencoder = typeof(JapaneseIncrementalFactories.ShiftJis.IncrementalEncoder),
                incrementaldecoder = typeof(JapaneseIncrementalFactories.ShiftJis.IncrementalDecoder),
            }),
            "idna" => RegistryEntry.Managed(new CodecInfo("idna")),
            "latin_1" => RegistryEntry.Managed(new CodecInfo("iso8859-1", "latin-1")),
            "raw_unicode_escape" => RegistryEntry.Managed(new CodecInfo("raw-unicode-escape")),
            "utf_8" => Utf8Descriptor(),
            "utf_8_sig" => RegistryEntry.Managed(new CodecInfo("utf-8-sig")),
            "utf_16" => RegistryEntry.Managed(new CodecInfo("utf-16")),
            "utf_16_le" => RegistryEntry.Managed(new CodecInfo("utf-16-le")),
            "utf_16_be" => RegistryEntry.Managed(new CodecInfo("utf-16-be")),
            "utf_32" => RegistryEntry.Managed(new CodecInfo("utf-32")),
            "utf_32_le" => RegistryEntry.Managed(new CodecInfo("utf-32-le")),
            "utf_32_be" => RegistryEntry.Managed(new CodecInfo("utf-32-be")),
            _ => null,
        };

        internal sealed class CodecInfo : PyTupleSubclass
        {
            string? _identifier;
            string? _standardName;

            internal void SetNativeIdentifier(string identifier)
            {
                _standardName = identifier;
                _identifier = identifier;
            }

            // Values passed by Python are preserved exactly; the tuple storage and
            // these writable attributes deliberately have independent lifetimes.
            public dynamic? encode, decode, streamreader, streamwriter;
            public dynamic? incrementalencoder, incrementaldecoder, name, _is_text_encoding;

            public CodecInfo(object? encode, object? decode, object? streamreader = null,
                object? streamwriter = null, object? incrementalencoder = null,
                object? incrementaldecoder = null, object? name = null,
                [PyKeywordOnly] object? _is_text_encoding = null)
                : base(new PyTuple<object?>(new object?[] { encode, decode, streamreader, streamwriter }))
            {
                this.encode = encode; this.decode = decode;
                this.streamreader = streamreader; this.streamwriter = streamwriter;
                this.incrementalencoder = incrementalencoder; this.incrementaldecoder = incrementaldecoder;
                this.name = name; this._is_text_encoding = _is_text_encoding ?? true;
            }

            internal CodecInfo(object? encode, object? decode, object? streamreader, object? streamwriter,
                object? incrementalencoder, object? incrementaldecoder, object? name, string? nativeIdentifier)
                : this(encode, decode, streamreader, streamwriter, incrementalencoder, incrementaldecoder, name)
            {
                _standardName = nativeIdentifier;
                _identifier = nativeIdentifier;
            }

            // Other registry descriptors retain their existing native hot paths.
            internal CodecInfo(string publicName, string? backend = null)
                : this((object)MakeStandardEncode(backend ?? publicName),
                       (object)MakeStandardDecode(backend ?? publicName))
            {
                _standardName = publicName; _identifier = backend ?? publicName;
                name = publicName;
                incrementalencoder = StandardIncrementalEncoder;
                incrementaldecoder = StandardIncrementalDecoder;
            }

            public delegate (PyBytes, long) StandardEncode(string text, string errors = "strict");
            public delegate (string, long) StandardDecode(object buffer, string errors = "strict");
            static StandardEncode MakeStandardEncode(string identifier) =>
                (text, errors) => (Builtins.encode(text, identifier, errors), Builtins.len(text));
            static StandardDecode MakeStandardDecode(string identifier) => (buffer, errors) =>
            {
                byte[] data = ByteOps.Buffer(buffer);
                return (ByteOps.Decode(data, identifier, errors), data.LongLength);
            };

            internal IncrementalEncoderFactory? StandardIncrementalEncoder => _standardName switch
            {
                "utf-8" => Utf8EncoderFactory,
                "utf-8-sig" => Utf8SigEncoderFactory,
                "utf-16" => Utf16EncoderFactory,
                "utf-16-le" => Utf16LeEncoderFactory,
                "utf-16-be" => Utf16BeEncoderFactory,
                "utf-32" => Utf32EncoderFactory,
                "utf-32-le" => Utf32LeEncoderFactory,
                "utf-32-be" => Utf32BeEncoderFactory,
                _ => null,
            };
            internal IncrementalDecoderFactory? StandardIncrementalDecoder => _standardName switch
            {
                "utf-8" => Utf8DecoderFactory,
                "utf-8-sig" => Utf8SigDecoderFactory,
                "utf-16" => Utf16DecoderFactory,
                "utf-16-le" => Utf16LeDecoderFactory,
                "utf-16-be" => Utf16BeDecoderFactory,
                "utf-32" => Utf32DecoderFactory,
                "utf-32-le" => Utf32LeDecoderFactory,
                "utf-32-be" => Utf32BeDecoderFactory,
                _ => null,
            };
            internal PyBytes EncodeValue(string text, string errors) =>
                Builtins.encode(text, _identifier!, errors);

            internal (string, long) DecodeValue(object buffer, string errors = "strict")
            {
                byte[] data = ByteOps.Buffer(buffer);
                return (ByteOps.Decode(data, _identifier!, errors), data.LongLength);
            }
        }

        public static (PyBytes, long) escape_decode(object data, string errors = "strict")
        {
            byte[] source = data is string text ? Encoding.UTF8.GetBytes(text) : ByteOps.Buffer(data);
            using var output = new MemoryStream(source.Length);
            for (int offset = 0; offset < source.Length; offset++)
            {
                byte current = source[offset];
                if (current != (byte)'\\') { output.WriteByte(current); continue; }
                int escape = offset;
                if (++offset == source.Length) throw new ArgumentException("Trailing \\ in string");
                byte next = source[offset];
                if (next == (byte)'\n') continue;

                int decoded = next switch
                {
                    (byte)'a' => 7, (byte)'b' => 8, (byte)'t' => 9, (byte)'n' => 10,
                    (byte)'v' => 11, (byte)'f' => 12, (byte)'r' => 13,
                    (byte)'\\' or (byte)'\'' or (byte)'"' => next,
                    _ => -1,
                };
                if (decoded >= 0) { output.WriteByte((byte)decoded); continue; }
                if (IsOctal(next))
                {
                    int octal = next - '0';
                    for (int digits = 1; digits < 3 && offset + 1 < source.Length && IsOctal(source[offset + 1]); digits++)
                        octal = octal * 8 + source[++offset] - '0';
                    output.WriteByte(unchecked((byte)octal));
                    continue;
                }
                if (next == (byte)'x')
                {
                    int count = 0, hexadecimal = 0;
                    while (count < 2 && offset + 1 < source.Length)
                    {
                        int digit = HexDigit(source[offset + 1]);
                        if (digit < 0) break;
                        offset++;
                        count++;
                        hexadecimal = 16 * hexadecimal + digit;
                    }
                    if (count == 2) output.WriteByte((byte)hexadecimal);
                    else if (errors == "replace") output.WriteByte((byte)'?');
                    else if (errors != "ignore")
                        throw new ArgumentException(errors == "strict" ? $"invalid \\x escape at position {escape}" :
                            $"decoding error; unknown error handling code: {errors}");
                    continue;
                }

                output.WriteByte((byte)'\\');
                output.WriteByte(next);
            }
            return (new PyBytes(output.ToArray()), source.LongLength);
        }

        internal static bool IsRawUnicodeEscape(string encoding) =>
            encoding.StartsWith("raw", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(encodings.normalize_encoding(encoding), "raw_unicode_escape", StringComparison.OrdinalIgnoreCase);

        public static (string, long) raw_unicode_escape_decode(object data, string? errors = null, bool final = true)
        {
            byte[] source = ByteOps.Buffer(data);
            var output = new StringBuilder(source.Length);
            int offset = 0;
            while (offset < source.Length)
            {
                int start = offset;
                byte current = source[offset++];
                if (current != '\\') { output.Append((char)current); continue; }
                if (offset == source.Length && !final) return (output.ToString(), start);
                if (offset == source.Length) { output.Append('\\'); break; }

                byte kind = source[offset++];
                if (kind is not ((byte)'u' or (byte)'U'))
                {
                    output.Append('\\').Append((char)kind);
                    continue;
                }

                int digits = kind == 'u' ? 4 : 8;
                int end = offset + digits;
                uint codePoint = 0;
                while (offset < source.Length && offset < end)
                {
                    int digit = HexDigit(source[offset]);
                    if (digit < 0) break;
                    codePoint = 16 * codePoint + (uint)digit;
                    offset++;
                }
                if (offset < end && offset == source.Length && !final) return (output.ToString(), start);
                if (offset == end && codePoint <= 0x10ffff)
                {
                    if (codePoint <= 0xffff) output.Append((char)codePoint);
                    else output.Append(char.ConvertFromUtf32((int)codePoint));
                    continue;
                }

                string reason = offset == end ? "\\Uxxxxxxxx out of range" : kind == 'u' ?
                    "truncated \\uXXXX escape" : "truncated \\UXXXXXXXX escape";
                switch (errors)
                {
                    case "ignore": break;
                    case "replace": output.Append('\ufffd'); break;
                    case "backslashreplace":
                        for (int index = start; index < offset; index++)
                            output.Append("\\x").Append(source[index].ToString("x2", CultureInfo.InvariantCulture));
                        break;
                    case null or "strict" or "surrogateescape" or "surrogatepass":
                        throw new UnicodeDecodeError("rawunicodeescape", new PyBytes(source), start, offset, reason);
                    case "xmlcharrefreplace" or "namereplace":
                        throw new InvalidCastException("don't know how to handle UnicodeDecodeError in error callback");
                    default: throw new LookupError($"unknown error handler name '{errors}'");
                }
            }
            return (output.ToString(), offset);
        }

        public static (PyBytes, long) raw_unicode_escape_encode(string text, string? errors = null)
        {
            using var output = new MemoryStream(text.Length);
            long length = 0;
            for (int offset = 0; offset < text.Length; offset++, length++)
            {
                char current = text[offset];
                if (current <= '\xff') output.WriteByte((byte)current);
                else if (char.IsHighSurrogate(current) && offset + 1 < text.Length && char.IsLowSurrogate(text[offset + 1]))
                {
                    int scalar = char.ConvertToUtf32(current, text[++offset]);
                    output.Write(Encoding.ASCII.GetBytes("\\U" + scalar.ToString("x8", CultureInfo.InvariantCulture)));
                }
                else output.Write(Encoding.ASCII.GetBytes("\\u" + ((int)current).ToString("x4", CultureInfo.InvariantCulture)));
            }
            return (new PyBytes(output.ToArray()), length);
        }

        static bool IsOctal(byte value) => value >= '0' && value <= '7';
        static int HexDigit(byte value) => value switch
        {
            >= (byte)'0' and <= (byte)'9' => value - '0',
            >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
            >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
            _ => -1,
        };
    }
}
