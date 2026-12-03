// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        static readonly IncrementalDecoderFactory Utf16DecoderFactory = MakeUtf16Decoder;
        static readonly IncrementalDecoderFactory Utf16LeDecoderFactory = MakeUtf16LeDecoder;
        static readonly IncrementalDecoderFactory Utf16BeDecoderFactory = MakeUtf16BeDecoder;
        static IncrementalUtf16Decoder MakeUtf16Decoder(string errors = "strict") => new(null, errors);
        static IncrementalUtf16Decoder MakeUtf16LeDecoder(string errors = "strict") => new(false, errors);
        static IncrementalUtf16Decoder MakeUtf16BeDecoder(string errors = "strict") => new(true, errors);

        static bool NativeBigEndian => !BitConverter.IsLittleEndian;

        internal static byte[] JoinEndianInput(byte[] pending, object input)
        {
            byte[] next = ByteOps.Buffer(input);
            if (pending.Length == 0) return next;
            var data = new byte[checked(pending.Length + next.Length)];
            pending.CopyTo(data, 0);
            next.CopyTo(data, pending.Length);
            return data;
        }

        static long EndianStateFlag(bool? fixedBigEndian, bool? order)
        {
            if (fixedBigEndian.HasValue) return 0;
            if (!order.HasValue) return 2;
            return order.Value == NativeBigEndian ? 0 : 1;
        }

        static bool? EndianStateOrder(long flag) => flag switch
        {
            0 => NativeBigEndian,
            1 => !NativeBigEndian,
            _ => null,
        };

        internal sealed class IncrementalUtf16Decoder : IncrementalDecoder
        {
            readonly bool? _fixedBigEndian;
            byte[] _buffer = Array.Empty<byte>();
            bool? _bigEndian;

            internal IncrementalUtf16Decoder(bool? fixedBigEndian, string errors) : base(errors)
            {
                _fixedBigEndian = fixedBigEndian;
                _bigEndian = fixedBigEndian;
            }

            public override string decode(object input, bool final = false)
            {
                byte[] data = JoinEndianInput(_buffer, input);
                bool? markerOrder = _bigEndian.HasValue ? null : ByteOps.WideBomOrder(data, width: 2);
                bool? order = _bigEndian ?? markerOrder;
                var (result, consumed) = ByteOps.DecodeWide(data, markerOrder.HasValue ? 2 : 0,
                    order ?? NativeBigEndian, width: 2, final, errors);
                if (!order.HasValue && consumed >= 2)
                    throw new UnicodeDecodeError("utf-16", new PyBytes(data), 0, 2, "Stream does not start with BOM");

                _buffer = data.AsSpan(Math.Min(consumed, data.Length)).ToArray();
                _bigEndian = order;
                return result;
            }

            public override (PyBytes, long) getstate() =>
                (new PyBytes((byte[])_buffer.Clone()), EndianStateFlag(_fixedBigEndian, _bigEndian));

            public override void setstate(object state)
            {
                var (buffer, flag) = DecoderStateTuple(state);
                _buffer = (byte[])buffer.Data.Clone();
                _bigEndian = _fixedBigEndian ?? EndianStateOrder(flag);
            }

            public override void reset()
            {
                _buffer = Array.Empty<byte>();
                _bigEndian = _fixedBigEndian;
            }
        }
    }
}
