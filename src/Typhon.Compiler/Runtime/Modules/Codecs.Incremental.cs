// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Buffers;
    using System.Text.Unicode;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        // Cached delegates make repeated descriptor and public factory accesses identical.
        public delegate IncrementalDecoder IncrementalDecoderFactory(string errors = "strict");
        static readonly IncrementalDecoderFactory Utf8DecoderFactory = MakeUtf8Decoder;
        static readonly IncrementalDecoderFactory Utf8SigDecoderFactory = MakeUtf8SigDecoder;
        static IncrementalUtf8Decoder MakeUtf8Decoder(string errors = "strict") => new(false, errors);
        static IncrementalUtf8Decoder MakeUtf8SigDecoder(string errors = "strict") => new(true, errors);

        internal class IncrementalDecoder(string errors = "strict")
        {
            public string errors = errors;
            public virtual string decode(object input, bool final = false) => throw new NotImplementedException();
            public virtual (PyBytes, long) getstate() => (PyBytes.Empty, 0);
            public virtual void setstate(object state) { }
            public virtual void reset() { }
        }

        internal static (PyBytes, long) DecoderStateTuple(object state) =>
            ((PyBytes, long))PyArgs.ConvertArgument(state, typeof((PyBytes, long)))!;

        internal sealed class IncrementalUtf8Decoder : IncrementalDecoder
        {
            readonly bool _signature;
            byte[] _buffer = Array.Empty<byte>();
            long _first;

            internal IncrementalUtf8Decoder(bool signature, string errors) : base(errors)
            {
                _signature = signature;
                _first = signature ? 1 : 0;
            }

            public override string decode(object input, bool final = false)
            {
                byte[] next = ByteOps.Buffer(input);
                byte[] data = new byte[checked(_buffer.Length + next.Length)];
                _buffer.CopyTo(data, 0);
                next.CopyTo(data, _buffer.Length);
                int prefix = 0;
                if (_signature && _first != 0)
                {
                    ReadOnlySpan<byte> bom = [0xef, 0xbb, 0xbf];
                    if (data.Length < bom.Length && bom.StartsWith(data))
                    {
                        _buffer = data;
                        return "";
                    }
                    _first = 0;
                    if (data.AsSpan().StartsWith(bom)) prefix = bom.Length;
                }

                ReadOnlySpan<byte> source = data.AsSpan(prefix);
                var decoded = DecodeUtf8Frame(source, final, errors);
                // The buffered decoder slices its original input even if a callback
                // replaced error.object; slicing beyond its length produces empty bytes.
                _buffer = source[Math.Min(decoded.Consumed, source.Length)..].ToArray();
                return decoded.Text;
            }

            public override (PyBytes, long) getstate() => (new PyBytes((byte[])_buffer.Clone()), _signature ? _first : 0);
            public override void setstate(object state)
            {
                var (buffer, flag) = DecoderStateTuple(state);
                _buffer = (byte[])buffer.Data.Clone();
                if (_signature) _first = flag;
            }
            public override void reset()
            {
                _buffer = Array.Empty<byte>();
                _first = _signature ? 1 : 0;
            }
        }

        // Shared non-framing UTF-8 conversion with CPython's consumed-byte result.
        static (string Text, int Consumed) DecodeUtf8Frame(ReadOnlySpan<byte> source, bool final, string errors)
        {
            char[] chars = new char[source.Length];
            OperationStatus status = Utf8.ToUtf16(source, chars, out int consumed, out int written,
                replaceInvalidSequences: false, isFinalBlock: final);
            if (status == OperationStatus.Done || status == OperationStatus.NeedMoreData)
                return (new string(chars, 0, written), consumed);
            if (status != OperationStatus.InvalidData)
                throw new InvalidOperationException("Unexpected UTF-8 conversion status");
            // CPython handles these policies directly even if their registry names
            // are overridden. Keep the existing stock/common-policy recovery.
            if (errors is "ignore" or "replace" or "surrogateescape")
            {
                int buffered = 0;
                if (!final)
                {
                    Span<char> scratch = stackalloc char[3];
                    for (int length = Math.Min(3, source.Length); length > 0; length--)
                    {
                        ReadOnlySpan<byte> tail = source[^length..];
                        OperationStatus tailStatus = Utf8.ToUtf16(tail, scratch, out int read, out _,
                            replaceInvalidSequences: false, isFinalBlock: false);
                        if ((tailStatus == OperationStatus.NeedMoreData && read == 0) ||
                            (length == 2 && tail[0] == 0xed && tail[1] is >= 0xa0 and <= 0xbf))
                        {
                            buffered = length;
                            break;
                        }
                    }
                }
                string result;
                try
                {
                    result = ByteOps.Decode(source[..(source.Length - buffered)].ToArray(), "utf-8", errors);
                }
                catch (UnicodeDecodeError error) when (buffered != 0)
                {
                    throw new UnicodeDecodeError(error.encoding, new PyBytes(source.ToArray()),
                        error.start, error.end, error.reason);
                }
                return (result, source.Length - buffered);
            }
            return ByteOps.DecodeUtf8Stateful(source.ToArray(), final, errors);
        }
    }
}
