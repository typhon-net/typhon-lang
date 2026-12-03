// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Collections.Generic;
    using Typhon.Runtime;

    internal static partial class _multibytecodec
    {
        public class MultibyteStreamReader
        {
            JapaneseDecoderState _state;
            string _errors;

            [PyNativeReadOnly]
            public object? stream { get; }

            public MultibyteStreamReader(object? stream, string errors = "strict")
            {
                _errors = IncrementalErrors(errors);
                _state = new(SubclassProfile(GetType()));
                this.stream = stream;
            }

            [PyNativeAllocationInitializer]
            public void __init__([PyPackedArguments] object?[] args,
                [PyKeywordArguments] IDictionary<string, object?>? kwargs = null) { }

            public string errors
            {
                get => _errors;
                set
                {
                    if (value == null) throw new InvalidCastException("errors must be a string");
                    int terminator = value.IndexOf('\0');
                    _errors = terminator < 0 ? value : value[..terminator];
                }
            }

            public string read([PyPositionalOnly] long size = -1) => ReadDecoded("read", size);

            public string readline([PyPositionalOnly] long size = -1) => ReadDecoded("readline", size);

            public List<string> readlines([PyPositionalOnly] long sizehint = -1) =>
                Builtins.splitlines(ReadDecoded("read", sizehint), keepends: true);

            public object? reset()
            {
                _state.Reset();
                return null;
            }

            string ReadDecoded(string method, long size)
            {
                if (size == 0) return "";
                while (true)
                {
                    object? read = Builtins.getattr(stream, method);
                    object? result = Builtins.__invoke(read, size < 0 ? [] : [size]);
                    if (result is not PyBytes bytes)
                        throw new InvalidCastException($"stream.{method}() returned a non-bytes object");

                    bool final = size < 0 || bytes.Count == 0;
                    string decoded;
                    try
                    {
                        decoded = _state.Decode(bytes, final, ref _errors);
                    }
                    catch when (final)
                    {
                        // Stream finalization discards pending bytes even when decoding fails.
                        _state.Reset();
                        throw;
                    }

                    if (final || decoded.Length != 0) return decoded;
                    // Request just enough input to make progress after a short frame.
                    size = 1;
                }
            }
        }
    }
}
