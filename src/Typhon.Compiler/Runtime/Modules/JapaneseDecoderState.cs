// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable

namespace Typhon.Runtime
{
    using System;
    using Typhon.Stdlib;

    internal struct JapaneseDecoderState
    {
        const int MaxPending = 8;
        readonly JapaneseCodePage _codec;
        byte[] _pending;

        internal JapaneseDecoderState(JapaneseCodePage codec)
        {
            _codec = codec;
            _pending = Array.Empty<byte>();
        }

        // Read the caller's current errors after acquiring its bytes-like input.
        internal string Decode(object input, bool final, ref string errors)
        {
            byte[] previous = _pending;
            byte[] data = codecs.JoinEndianInput(previous, input);
            _pending = Array.Empty<byte>();
            bool finalFlush = false;
            string text;
            int consumed;
            try
            {
                (text, consumed) = _codec.DecodeFrame(data, final, errors, incremental: true, out finalFlush);
            }
            catch when (finalFlush)
            {
                // The native multibyte decoder restores the previous pending bytes when the final flush fails.
                _pending = previous;
                throw;
            }

            int pending = data.Length - consumed;
            if (pending > MaxPending)
                throw new UnicodeDecodeError(_codec.Name, new PyBytes((byte[])data.Clone()), 0, data.Length,
                    "pending buffer overflow");
            if (pending != 0) _pending = data.AsSpan(consumed).ToArray();
            return text;
        }

        internal readonly (PyBytes, long) GetState() =>
            (_pending.Length == 0 ? PyBytes.Empty : new PyBytes((byte[])_pending.Clone()), 0);

        internal void SetState(object state)
        {
            var (buffer, _) = codecs.DecoderStateTuple(state);
            if (buffer.Count > MaxPending)
                throw new UnicodeDecodeError(_codec.Name, buffer, 0, buffer.Count, "pending buffer too large");
            _pending = (byte[])buffer.Data.Clone();
        }

        internal void Reset() => _pending = Array.Empty<byte>();
    }
}
