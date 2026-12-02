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
    using System.Text;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        static readonly ConcurrentDictionary<string, CodecInfo> LookupCache = new(StringComparer.Ordinal);
        static readonly SearchValues<char> RegistryKeyChanges = SearchValues.Create(" ABCDEFGHIJKLMNOPQRSTUVWXYZ");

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

        public static PyBytes encode(string obj, string encoding = "utf-8", string errors = "strict") =>
            lookup(encoding).EncodeValue(obj, errors);

        public static string decode(object obj, string encoding = "utf-8", string errors = "strict") =>
            lookup(encoding).decode(obj, errors).Item1;

        public static CodecInfo lookup(string encoding) =>
            LookupCache.GetOrAdd(RegistryKey(encoding), static (key, requested) => ResolveCodec(key, requested), encoding);

        public static IncrementalDecoderFactory getincrementaldecoder(string encoding) =>
            lookup(encoding).incrementaldecoder ?? throw new LookupError(encoding);

        public static IncrementalEncoderFactory getincrementalencoder(string encoding) =>
            lookup(encoding).incrementalencoder ?? throw new LookupError(encoding);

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

        static CodecInfo ResolveCodec(string key, string requested)
        {
            if (requested.Contains('\0')) throw new ArgumentException("embedded null character");

            // The registry key preserves underscores and repeated punctuation. Only the standard
            // search normalizes those spellings when it resolves a module through the alias table.
            string normalized = encodings.normalize_encoding(key);
            var aliases = encodings.aliases_.aliases;
            if ((aliases.TryGetValue(normalized, out var alias) ||
                 (normalized.Contains('.') && aliases.TryGetValue(normalized.Replace('.', '_'), out alias))) &&
                StandardCodec(alias) is CodecInfo aliased)
                return aliased;
            if (StandardCodec(normalized) is CodecInfo standard) return standard;

            try
            {
                if (IsIdna(requested)) return new CodecInfo("idna");
                string fallback = requested.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
                var codec = ByteOps.EncodingOf(fallback, "strict");
                return new CodecInfo(codec.WebName == "us-ascii" ? "ascii" : codec.WebName);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            {
                throw new LookupError($"unknown encoding: {requested}");
            }
        }

        // Only expose standard aliases for codecs with an existing backing implementation.
        static CodecInfo? StandardCodec(string module) => module switch
        {
            "ascii" => new CodecInfo("ascii"),
            "cp437" => new CodecInfo("cp437"),
            "cp1252" => new CodecInfo("cp1252"),
            "idna" => new CodecInfo("idna"),
            "latin_1" => new CodecInfo("iso8859-1", "latin-1"),
            "raw_unicode_escape" => new CodecInfo("raw-unicode-escape"),
            "utf_8" => new CodecInfo("utf-8"),
            "utf_8_sig" => new CodecInfo("utf-8-sig"),
            "utf_16" => new CodecInfo("utf-16"),
            "utf_16_le" => new CodecInfo("utf-16-le"),
            "utf_16_be" => new CodecInfo("utf-16-be"),
            "utf_32" => new CodecInfo("utf-32"),
            "utf_32_le" => new CodecInfo("utf-32-le"),
            "utf_32_be" => new CodecInfo("utf-32-be"),
            _ => null,
        };

        internal sealed class CodecInfo(string publicName, string? backend = null)
        {
            readonly string _identifier = backend ?? publicName;

            // All descriptors constructed here represent text encodings.
            public bool _is_text_encoding = true;

            public string name => publicName;
            public IncrementalEncoderFactory? incrementalencoder => publicName switch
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
            public IncrementalDecoderFactory? incrementaldecoder => publicName switch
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
            public (PyBytes, long) encode(string text, string errors = "strict") =>
                (EncodeValue(text, errors), Builtins.len(text));

            internal PyBytes EncodeValue(string text, string errors) =>
                Builtins.encode(text, _identifier, errors);

            public (string, long) decode(object buffer, string errors = "strict")
            {
                byte[] data = ByteOps.Buffer(buffer);
                return (ByteOps.Decode(data, _identifier, errors), data.LongLength);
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
