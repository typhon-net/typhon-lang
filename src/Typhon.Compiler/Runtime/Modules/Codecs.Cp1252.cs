// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Buffers;
    using System.Globalization;
    using System.IO;
    using System.Text;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        internal static bool IsCp1252(string encoding)
        {
            if (!encoding.Contains("1252", StringComparison.Ordinal)) return false;
            string normalized = encodings.normalize_encoding(encoding);
            if (normalized == "cp1252") return true;
            var aliases = encodings.aliases_.aliases;
            return (aliases.TryGetValue(normalized, out var alias) ||
                    (normalized.Contains('.') && aliases.TryGetValue(normalized.Replace('.', '_'), out alias))) && alias == "cp1252";
        }

        internal static string DecodeCp1252(byte[] data, string errors) => Cp1252Engine.DecodeCp1252(data, errors);
        internal static byte[] EncodeCp1252(string text, string errors) => Cp1252Engine.EncodeCp1252(text, errors);

        static class Cp1252Engine
        {
            const string CharmapReason = "character maps to <undefined>";
            static readonly Encoding Cp1252 = CodePagesEncodingProvider.Instance.GetEncoding(
                1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
            static readonly SearchValues<byte> Cp1252Holes = SearchValues.Create((byte[])[0x81, 0x8d, 0x8f, 0x90, 0x9d]);
            static readonly SearchValues<char> Cp1252HoleChars = SearchValues.Create("\u0081\u008d\u008f\u0090\u009d");

            // Initialize the representability set only after valid bulk encoding fails.
            static class Cp1252Map
            {
                internal static readonly SearchValues<char> Valid = Make();
                static SearchValues<char> Make()
                {
                    var all = new byte[256];
                    for (int i = 0; i < all.Length; i++) all[i] = (byte)i;
                    string decoded = Cp1252.GetString(all);
                    var valid = new StringBuilder(251);
                    for (int i = 0; i < all.Length; i++)
                        if (!Cp1252Holes.Contains(all[i])) valid.Append(decoded[i]);
                    return SearchValues.Create(valid.ToString());
                }
            }

            internal static string DecodeCp1252(byte[] data, string errors)
            {
                if (!data.AsSpan().ContainsAny(Cp1252Holes)) return Cp1252.GetString(data);
                var output = new StringBuilder(data.Length);
                var bytes = new PyBytes(data);
                UnicodeDecodeError? error = null;
                object? handler = null;
                int position = 0;
                while (true)
                {
                    var remaining = bytes.Data.AsSpan(position);
                    int next = remaining.IndexOfAny(Cp1252Holes);
                    if (next < 0) { output.Append(Cp1252.GetString(remaining)); return output.ToString(); }
                    output.Append(Cp1252.GetString(remaining[..next]));
                    int start = position + next;
                    if (error == null)
                    {
                        error = new UnicodeDecodeError("charmap", bytes, start, start + 1, CharmapReason);
                        handler = lookup_error(errors);
                    }
                    else { error.start = start; error.end = start + 1; error.reason = CharmapReason; }
                    var (replacement, nextPosition) = InvokeDecodeErrorHandler(handler!, error);
                    output.Append(replacement);
                    bytes = error.RequireBytesObject();
                    position = ByteOps.ErrorHandlerPosition(nextPosition, bytes.Data.Length);
                }
            }

            internal static byte[] EncodeCp1252(string text, string errors)
            {
                if (!text.AsSpan().ContainsAny(Cp1252HoleChars))
                {
                    try { return Cp1252.GetBytes(text); }
                    catch (EncoderFallbackException) { }
                }
                var offsets = new StringOffsets(text);
                using var output = new MemoryStream();
                UnicodeEncodeError? error = null;
                object? handler = null;
                int position = 0;
                while (position < text.Length)
                {
                    int start = position;
                    int validLength = text.AsSpan(position).IndexOfAnyExcept(Cp1252Map.Valid);
                    position = validLength < 0 ? text.Length : position + validLength;
                    if (position > start) output.Write(Cp1252.GetBytes(text.AsSpan(start, position - start).ToString()));
                    if (position == text.Length) break;
                    start = position;
                    do { position += char.IsSurrogatePair(text, position) ? 2 : 1; }
                    while (position < text.Length && !Cp1252Map.Valid.Contains(text[position]));
                    int startPoint = offsets.ToCodePoint(start), endPoint = offsets.ToCodePoint(position);
                    if (error == null) error = new UnicodeEncodeError("charmap", text, startPoint, endPoint, CharmapReason);
                    else { error.start = startPoint; error.end = endPoint; error.reason = CharmapReason; }
                    if (errors == "strict") throw error;
                    if (errors == "ignore") continue;
                    if (errors == "replace")
                    {
                        for (int i = startPoint; i < endPoint; i++) output.WriteByte((byte)'?');
                        continue;
                    }
                    if (errors == "xmlcharrefreplace")
                    {
                        for (int i = startPoint; i < endPoint; i++)
                        {
                            string replacement = "&#" + StringOffsets.At(text, offsets.ToCodeUnit(i)).ToString(CultureInfo.InvariantCulture) + ";";
                            output.Write(Cp1252.GetBytes(replacement));
                        }
                        continue;
                    }
                    handler ??= lookup_error(errors);
                    var (replacementValue, nextPosition) = InvokeEncodeErrorHandler(handler, error);
                    if (replacementValue is PyBytes replacementBytes) output.Write(replacementBytes.Data);
                    else
                    {
                        string replacement = (string)replacementValue;
                        try
                        {
                            if (replacement.AsSpan().ContainsAny(Cp1252HoleChars)) throw error;
                            output.Write(Cp1252.GetBytes(replacement));
                        }
                        catch (EncoderFallbackException) { throw error; }
                    }
                    position = offsets.ToCodeUnit(ByteOps.ErrorHandlerPosition(nextPosition, offsets.Length));
                }
                return output.ToArray();
            }

        }
    }
}
