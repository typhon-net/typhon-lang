// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable

namespace Typhon.Runtime
{
    using System;
    using System.Buffers;
    using System.Collections.Frozen;
    using System.Linq;
    using System.Text;
    using Typhon.Stdlib;

    internal sealed partial class JapaneseCodePage
    {
        const int Reject = -1;
        const string Illegal = "illegal multibyte sequence";
        const string Incomplete = "incomplete multibyte sequence";
        static readonly Encoding Windows932 = CodePagesEncodingProvider.Instance.GetEncoding(
            932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
            ?? throw new PlatformNotSupportedException("Windows code page 932 is unavailable");

        readonly string _name;
        readonly byte[] _frameLengths = new byte[256];
        readonly FrozenDictionary<int, int> _decodeChanges;
        readonly FrozenDictionary<int, int> _encodeChanges;
        readonly SearchValues<char> _encodeKeys;

        internal static JapaneseCodePage Cp932 => Cp932Codec.Value;
        internal static JapaneseCodePage ShiftJis => ShiftJisCodec.Value;
        internal string Name => _name;

        static class Cp932Codec { internal static readonly JapaneseCodePage Value = MakeCp932(); }
        static class ShiftJisCodec { internal static readonly JapaneseCodePage Value = MakeShiftJis(); }

        JapaneseCodePage(string name, string leads, string illegal, (int Key, int Value)[] decodeChanges,
            (int Key, int Value)[] encodeChanges)
        {
            _name = name;
            Array.Fill(_frameLengths, (byte)1);
            foreach (byte value in Convert.FromHexString(leads)) _frameLengths[value] = 2;
            foreach (byte value in Convert.FromHexString(illegal)) _frameLengths[value] = 0;
            _decodeChanges = decodeChanges.ToFrozenDictionary(change => change.Key, change => change.Value);
            _encodeChanges = encodeChanges.ToFrozenDictionary(change => change.Key, change => change.Value);
            _encodeKeys = SearchValues.Create(string.Concat(encodeChanges.Select(change => (char)change.Key)));
        }

        const int PolicyRunSize = 4096;

        internal string Decode(byte[] data) => DecodeWithErrors(data, "strict");

        internal string DecodeWithErrors(byte[] data, string errors) =>
            DecodeFrame(data, final: true, errors, incremental: false, out _).Text;

        internal (string Text, int Consumed) DecodeFrame(byte[] data, bool final, string errors,
            bool incremental, out bool finalFlush)
        {
            finalFlush = false;
            if (Ascii.IsValid(data)) return (Windows932.GetString(data), data.Length);
            bool strict = errors == "strict";
            StringBuilder? output = null;
            UnicodeDecodeError? callbackError = null;
            int offset = 0;
            while (offset < data.Length)
            {
                int limit = strict ? data.Length : offset + Math.Min(data.Length - offset, PolicyRunSize);
                var boundary = FindDecodeBoundary(data, offset, limit);
                string prefix;
                try { prefix = Windows932.GetString(data.AsSpan(offset, boundary.Offset - offset)); }
                catch (DecoderFallbackException error)
                {
                    boundary = (offset + error.Index, 0, 0, Illegal);
                    prefix = Windows932.GetString(data.AsSpan(offset, error.Index));
                }
                if (boundary.Offset == data.Length || (!final && boundary.Reason == Incomplete))
                    return (output == null ? prefix : output.Append(prefix).ToString(), boundary.Offset);

                (output ??= new StringBuilder(data.Length)).Append(prefix);
                if (boundary.Reason is string reason)
                {
                    offset = boundary.Offset;
                    finalFlush = incremental && reason == Incomplete;
                    if (strict) throw NewDecodeError(data, offset, reason);
                    if (errors == "replace") output.Append('\ufffd');
                    if (errors is "replace" or "ignore")
                    {
                        offset++;
                        continue;
                    }

                    if (callbackError == null) callbackError = NewDecodeError(data, offset, reason);
                    else
                    {
                        callbackError.start = offset;
                        callbackError.end = offset + 1;
                        callbackError.reason = reason;
                    }
                    var (replacement, position) = codecs.InvokeMultibyteErrorHandler(errors, callbackError);
                    output.Append((string)replacement);
                    // The native multibyte codec keeps reading the original buffer if the error was mutated.
                    offset = codecs.MultibyteErrorHandlerPosition(position, data.Length);
                    // The incremental final flush handles the incomplete suffix once.
                    if (finalFlush) return (output.ToString(), offset);
                    continue;
                }

                offset = boundary.Offset + boundary.Width;
                if (boundary.Width != 0) output.Append((char)boundary.Replacement);
            }
            return (output?.ToString() ?? "", offset);
        }

        (int Offset, int Width, int Replacement, string? Reason) FindDecodeBoundary(byte[] data, int offset, int limit)
        {
            while (offset < limit)
            {
                int first = data[offset];
                int width = _frameLengths[first];
                if (width == 0) return (offset, 0, 0, Illegal);
                if (width > data.Length - offset) return (offset, 0, 0, Incomplete);

                int key = width == 1 ? first : (first << 8) | data[offset + 1];
                if (_decodeChanges.TryGetValue(key, out int replacement))
                    return (offset, width, replacement, replacement == Reject ? Illegal : null);
                offset += width;
            }
            return (offset, 0, 0, null);
        }

        UnicodeDecodeError NewDecodeError(byte[] data, int offset, string reason) =>
            new(_name, new PyBytes(data.ToArray()), offset, offset + 1, reason);

        internal byte[] Encode(string text) => EncodeWithErrors(text, "strict");

        internal byte[] EncodeWithErrors(string text, string errors)
        {
            bool strict = errors == "strict";
            if (!text.AsSpan().ContainsAny(_encodeKeys))
            {
                try { return Windows932.GetBytes(text); }
                catch (EncoderFallbackException error)
                {
                    if (strict) throw NewEncodeError(text, error.Index);
                }
            }

            var output = new ArrayBufferWriter<byte>(text.Length);
            UnicodeEncodeError? callbackError = null;
            StringOffsets? offsets = null;
            int offset = 0;
            while (offset < text.Length)
            {
                int limit = strict ? text.Length : offset + Math.Min(text.Length - offset, PolicyRunSize);
                if (limit < text.Length && char.IsSurrogatePair(text, limit - 1)) limit++;
                int change = text.AsSpan(offset, limit - offset).IndexOfAny(_encodeKeys);
                int runEnd = change < 0 ? limit : offset + change;
                try
                {
                    WriteEncodeRun(text.AsSpan(offset, runEnd - offset), output);
                    offset = runEnd;
                    if (change < 0) continue;
                    int encoded = _encodeChanges[text[offset]];
                    if (encoded != Reject)
                    {
                        WriteEncodedScalar(output, encoded);
                        offset++;
                        continue;
                    }
                }
                catch (EncoderFallbackException error)
                {
                    WriteEncodeRun(text.AsSpan(offset, error.Index), output);
                    offset += error.Index;
                }

                if (strict) throw NewEncodeError(text, offset);
                if (errors == "replace") WriteEncodedScalar(output, '?');
                if (errors is "replace" or "ignore")
                {
                    offset += char.IsSurrogatePair(text, offset) ? 2 : 1;
                    continue;
                }

                offsets ??= new StringOffsets(text);
                int codePoint = offsets.Value.ToCodePoint(offset);
                if (callbackError == null)
                    callbackError = new UnicodeEncodeError(_name, text, codePoint, codePoint + 1, Illegal);
                else
                {
                    callbackError.start = codePoint;
                    callbackError.end = codePoint + 1;
                    callbackError.reason = Illegal;
                }

                var (replacement, position) = codecs.InvokeMultibyteErrorHandler(errors, callbackError);
                output.Write(replacement is PyBytes bytes ? bytes.Data.AsSpan() : Encode((string)replacement).AsSpan());
                offset = offsets.Value.ToCodeUnit(codecs.MultibyteErrorHandlerPosition(position, offsets.Value.Length));
            }
            return output.WrittenSpan.ToArray();
        }

        static void WriteEncodedScalar(ArrayBufferWriter<byte> output, int encoded)
        {
            int width = encoded > byte.MaxValue ? 2 : 1;
            Span<byte> destination = output.GetSpan(width);
            if (width == 2) destination[0] = (byte)(encoded >> 8);
            destination[width - 1] = (byte)encoded;
            output.Advance(width);
        }

        static void WriteEncodeRun(ReadOnlySpan<char> run, ArrayBufferWriter<byte> output)
        {
            if (!run.IsEmpty)
                output.Advance(Windows932.GetBytes(run, output.GetSpan(Windows932.GetMaxByteCount(run.Length))));
        }

        UnicodeEncodeError NewEncodeError(string text, int offset)
        {
            int start = StringOffsets.CountCodePoints(text.AsSpan(0, offset));
            return new UnicodeEncodeError(_name, text, start, start + 1, Illegal);
        }
    }
}
