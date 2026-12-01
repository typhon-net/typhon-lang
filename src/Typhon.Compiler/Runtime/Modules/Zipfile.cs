// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981 // Retain Python's module names.

namespace Typhon.Stdlib
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Text;
    using Typhon.Runtime;

    internal static partial class zipfile
    {
        public const long ZIP_STORED = 0;
        public const long ZIP_DEFLATED = 8;

        public sealed class BadZipFile(string message) : Exception(message);

        /// <summary>Read and write standard ZIP entries through the framework archive.</summary>
        internal sealed class ZipFile : IDisposable
        {
            static readonly Encoding LegacyNames = CodePagesEncodingProvider.Instance.GetEncoding(437)!;
            readonly ZipArchive _archive;
            readonly Stream _stream;
            readonly Stream? _ownedStream;
            readonly long _compression;
            readonly List<string> _names = new();
            readonly Dictionary<string, ZipArchiveEntry> _members = new(StringComparer.Ordinal);
            bool _closed;

            public ZipFile(object file, string mode = "r", long compression = ZIP_STORED)
            {
                if (mode is not ("r" or "w" or "x" or "a"))
                    throw new ArgumentException("ZipFile requires mode 'r', 'w', 'x', or 'a'");
                Compression(compression);
                _compression = compression;

                Stream stream;
                if (file is io.IOBase pythonFile)
                {
                    pythonFile._checkClosed();
                    if (mode is "r" or "a") pythonFile._checkReadable();
                    if (mode != "r") pythonFile._checkWritable();
                    stream = StreamOps.StreamOf(pythonFile);
                }
                else if (file is Stream || Builtins.hasattr(file, mode == "r" ? "read" : "write"))
                    stream = StreamOps.StreamOf(file);
                else
                    stream = _ownedStream = StreamOps.OpenFile(os_.__path(file), mode == "a" ? "a+b" : mode + "b");

                _stream = stream;
                try
                {
                    _archive = OpenArchive(stream, mode);
                    if (_archive.Mode != ZipArchiveMode.Create)
                        RememberExistingEntries();
                }
                catch (InvalidDataException)
                {
                    _ownedStream?.Dispose();
                    throw new BadZipFile("File is not a zip file");
                }
                catch { _ownedStream?.Dispose(); throw; }
            }

            static ZipArchive OpenArchive(Stream stream, string mode)
            {
                if (mode == "r") return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, LegacyNames);
                if (mode == "a")
                {
                    try { return new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true, Encoding.UTF8); }
                    catch (InvalidDataException) { stream.Seek(0, SeekOrigin.End); }
                }
                return new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
            }

            static CompressionLevel Compression(long method) => method switch
            {
                ZIP_STORED => CompressionLevel.NoCompression,
                ZIP_DEFLATED => CompressionLevel.Optimal,
                _ => throw new NotImplementedException("That compression method is not supported"),
            };

            void CheckOpen()
            {
                if (_closed) throw new ArgumentException("Attempt to use ZIP archive that was already closed");
            }

            void CheckWritable()
            {
                CheckOpen();
                if (_archive.Mode == ZipArchiveMode.Read)
                    throw new ArgumentException("write() requires mode 'w', 'x', or 'a'");
            }

            void RememberExistingEntries()
            {
                if (_archive.Mode == ZipArchiveMode.Update &&
                    _archive.Entries.Any(entry => !Ascii.IsValid(entry.FullName)))
                {
                    // Update writes new names in UTF-8. Read existing unflagged names with Python's CP437 fallback.
                    using var metadata = new ZipArchive(_stream, ZipArchiveMode.Read, leaveOpen: true, LegacyNames);
                    for (int i = 0; i < _archive.Entries.Count; i++)
                        Remember(_archive.Entries[i], metadata.Entries[i].FullName);
                    return;
                }
                foreach (var entry in _archive.Entries) Remember(entry, entry.FullName);
            }

            void Remember(ZipArchiveEntry entry, string name)
            {
                _names.Add(name);
                _members[name] = entry;
            }

            ZipArchiveEntry CreateEntry(string name, CompressionLevel level)
            {
                if (_members.ContainsKey(name))
                    warnings.warn("Duplicate name: " + Builtins.repr(name), typeof(UserWarning), stacklevel: 2);
                var entry = _archive.CreateEntry(name, level);
                Remember(entry, entry.FullName);
                return entry;
            }

            public List<string> namelist() => new(_names);

            public PyBytes read(string name)
            {
                CheckOpen();
                if (!_members.TryGetValue(name, out var entry))
                {
                    string message = $"There is no item named {Builtins.repr(name)} in the archive";
                    var error = new KeyNotFoundException(message);
                    PyExc.SetArgs(error, new PyTuple<object?>([message]));
                    throw error;
                }
                try
                {
                    using var input = entry.Open();
                    if (_archive.Mode == ZipArchiveMode.Read &&
                        entry.Length is >= 0 and <= io.DEFAULT_BUFFER_SIZE)
                    {
                        var bytes = new byte[(int)entry.Length];
                        input.ReadExactly(bytes);
                        if (input.ReadByte() >= 0) throw new InvalidDataException("Unexpected entry length");
                        return new PyBytes(bytes);
                    }
                    return StreamOps.Read(input, -1);
                }
                catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
                {
                    throw new BadZipFile($"Bad CRC-32 for file {Builtins.repr(name)}");
                }
            }

            static string PortableName(string name)
            {
                if (OperatingSystem.IsWindows()) name = name.Replace('\\', '/');
                int nul = name.IndexOf('\0');
                return nul < 0 ? name : name[..nul];
            }

            public void write(object filename, string? arcname = null, long? compress_type = null)
            {
                CheckWritable();
                string source = os_.__path(filename);
                string name = arcname ?? source;
                string root = System.IO.Path.GetPathRoot(name) ?? "";
                name = PortableName(name[root.Length..]).TrimStart('/');
                var file = os_.stat(source);
                bool directory = stat.S_ISDIR(file.st_mode);
                if (directory) name = name.TrimEnd('/') + "/";
                var timestamp = new DateTimeOffset(File.GetLastWriteTime(source));
                if (timestamp.Year < 1980) throw new ArgumentException("ZIP does not support timestamps before 1980");
                var compression = directory ? CompressionLevel.NoCompression : Compression(compress_type ?? _compression);

                using var input = directory ? null : File.OpenRead(source);
                var entry = CreateEntry(name, compression);
                entry.LastWriteTime = timestamp;
                entry.ExternalAttributes = unchecked((int)((file.st_mode & 0xffff) << 16)) | (directory ? 0x10 : 0);
                if (input != null)
                {
                    using var output = entry.Open();
                    input.CopyTo(output);
                }
            }

            public void writestr(string arcname, object data, long? compress_type = null)
            {
                CheckWritable();
                var bytes = data is string text ? Encoding.UTF8.GetBytes(text) : ByteOps.From(data);
                var entry = CreateEntry(PortableName(arcname), Compression(compress_type ?? _compression));
                using var output = entry.Open();
                output.Write(bytes);
            }

            public ZipFile __enter__() { CheckOpen(); return this; }

            public bool __exit__(object? type, object? value, object? traceback)
            {
                close();
                return false;
            }

            public void close()
            {
                if (_closed) return;
                _closed = true;
                try
                {
                    _archive.Dispose();
                    if (_stream.CanWrite) _stream.Flush();
                }
                finally { _ownedStream?.Dispose(); }
            }

            public void Dispose() => close();
        }
    }
}
