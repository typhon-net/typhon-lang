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
        public delegate IncrementalUnicodeEncoder IncrementalEncoderFactory(string errors = "strict");
        static readonly IncrementalEncoderFactory Utf8EncoderFactory = MakeUtf8Encoder;
        static readonly IncrementalEncoderFactory Utf8SigEncoderFactory = MakeUtf8SigEncoder;
        static IncrementalUnicodeEncoder MakeUtf8Encoder(string errors = "strict") => new(false, errors);
        static IncrementalUnicodeEncoder MakeUtf8SigEncoder(string errors = "strict") => new(true, errors);

        static readonly IncrementalEncoderFactory Utf16EncoderFactory = MakeUtf16Encoder;
        static readonly IncrementalEncoderFactory Utf16LeEncoderFactory = MakeUtf16LeEncoder;
        static readonly IncrementalEncoderFactory Utf16BeEncoderFactory = MakeUtf16BeEncoder;
        static readonly IncrementalEncoderFactory Utf32EncoderFactory = MakeUtf32Encoder;
        static readonly IncrementalEncoderFactory Utf32LeEncoderFactory = MakeUtf32LeEncoder;
        static readonly IncrementalEncoderFactory Utf32BeEncoderFactory = MakeUtf32BeEncoder;
        static IncrementalUnicodeEncoder MakeUtf16Encoder(string errors = "strict") => new("utf-16", true, errors);
        static IncrementalUnicodeEncoder MakeUtf16LeEncoder(string errors = "strict") => new("utf-16-le", false, errors);
        static IncrementalUnicodeEncoder MakeUtf16BeEncoder(string errors = "strict") => new("utf-16-be", false, errors);
        static IncrementalUnicodeEncoder MakeUtf32Encoder(string errors = "strict") => new("utf-32", true, errors);
        static IncrementalUnicodeEncoder MakeUtf32LeEncoder(string errors = "strict") => new("utf-32-le", false, errors);
        static IncrementalUnicodeEncoder MakeUtf32BeEncoder(string errors = "strict") => new("utf-32-be", false, errors);

        internal sealed class IncrementalUnicodeEncoder
        {
            readonly bool _signature;
            readonly string? _wideEncoding;
            readonly string? _wideSteadyEncoding;
            readonly bool _wideNative;
            long _first;
            public string errors;

            internal IncrementalUnicodeEncoder(bool signature, string errors)
            {
                _signature = signature;
                _first = signature ? 1 : 0;
                this.errors = errors;
            }

            internal IncrementalUnicodeEncoder(string encoding, bool native, string errors)
            {
                _wideEncoding = encoding;
                _wideSteadyEncoding = native ? encoding + (BitConverter.IsLittleEndian ? "-le" : "-be") : encoding;
                _wideNative = native;
                _first = native ? 2 : 0;
                this.errors = errors;
            }

            public PyBytes encode(string input, bool final = false)
            {
                if (_wideEncoding != null)
                {
                    string encoding = _wideNative && _first == 0 ? _wideSteadyEncoding! : _wideEncoding;
                    byte[] wide = ByteOps.Encode(input, encoding, errors);
                    if (_wideNative) _first = 0;
                    return new PyBytes(wide);
                }
                bool prepend = _signature && _first != 0;
                if (prepend) _first = 0;
                byte[] encoded = ByteOps.Encode(input, "utf-8", errors);
                return new PyBytes(prepend ? [0xef, 0xbb, 0xbf, .. encoded] : encoded);
            }

            public long getstate() => _signature || _wideNative ? _first : 0;
            public void setstate(long state)
            {
                if (_wideNative) _first = state == 0 ? 0 : 2;
                else if (_signature) _first = state;
            }
            public void reset() { _first = _wideNative ? 2 : _signature ? 1 : 0; }
        }
    }
}
