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
        static readonly IncrementalDecoderFactory Utf32DecoderFactory = MakeUtf32Decoder;
        static readonly IncrementalDecoderFactory Utf32LeDecoderFactory = MakeUtf32LeDecoder;
        static readonly IncrementalDecoderFactory Utf32BeDecoderFactory = MakeUtf32BeDecoder;
        static IncrementalUtf32Decoder MakeUtf32Decoder(string errors = "strict") => new(null, errors);
        static IncrementalUtf32Decoder MakeUtf32LeDecoder(string errors = "strict") => new(false, errors);
        static IncrementalUtf32Decoder MakeUtf32BeDecoder(string errors = "strict") => new(true, errors);

        internal sealed class IncrementalUtf32Decoder : IncrementalDecoder
        {
            readonly bool? _fixedBigEndian;
            byte[] _buffer = Array.Empty<byte>();
            bool? _bigEndian;

            internal IncrementalUtf32Decoder(bool? fixedBigEndian, string errors) : base(errors)
            {
                _fixedBigEndian = fixedBigEndian;
                _bigEndian = fixedBigEndian;
            }

            public override string decode(object input, bool final = false)
            {
                byte[] data = JoinEndianInput(_buffer, input);
                bool? markerOrder = _bigEndian.HasValue ? null : ByteOps.WideBomOrder(data, width: 4);
                bool? order = _bigEndian ?? markerOrder;
                var (text, consumed) = ByteOps.DecodeWide(data, markerOrder.HasValue ? 4 : 0,
                    order ?? NativeBigEndian, width: 4, final, errors);
                if (!order.HasValue && consumed >= 4)
                    throw new UnicodeDecodeError("utf-32", new PyBytes((byte[])data.Clone()), 0, 4,
                        "Stream does not start with BOM");

                _buffer = data.AsSpan(Math.Min(consumed, data.Length)).ToArray();
                _bigEndian = order;
                return text;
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
