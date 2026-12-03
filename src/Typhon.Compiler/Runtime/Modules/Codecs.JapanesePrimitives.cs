// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using Typhon.Runtime;

    internal static class _codecs_jp
    {
        static _codecs_jp() => Builtins.__remember_class_module(typeof(MultibyteCodec), "_multibytecodec");

        public static MultibyteCodec getcodec([PyPositionalOnly] object? encoding)
        {
            string name = encoding switch
            {
                string text => text,
                PyString text => text.Text,
                PyStrEnum member => member.value,
                _ => throw new InvalidCastException("encoding name must be a string."),
            };
            // CPython's private factory compares the NUL-terminated name.
            ReadOnlySpan<char> prefix = name.AsSpan();
            int terminator = prefix.IndexOf('\0');
            if (terminator >= 0) prefix = prefix[..terminator];
            return prefix switch
            {
                "cp932" => new MultibyteCodec(JapaneseCodePage.Cp932),
                "shift_jis" => new MultibyteCodec(JapaneseCodePage.ShiftJis),
                _ => throw new LookupError("no such codec is supported."),
            };
        }
    }
}

namespace Typhon.Runtime
{
    using System;

    internal sealed class MultibyteCodec(JapaneseCodePage codec)
    {
        internal JapaneseCodePage Profile => codec;

        public (PyBytes, long) encode(object? input, string? errors = null)
        {
            string policy = ErrorPolicy(errors);
            string text = Builtins.str(input);
            return (new PyBytes(codec.EncodeWithErrors(text, policy)), Builtins.len(text));
        }

        public (string, long) decode(object? input, string? errors = null)
        {
            if (!ByteOps.IsBuffer(input))
                throw new InvalidCastException($"a bytes-like object is required, not '{Builtins.PyTypeName(Builtins.__type_of(input))}'");
            byte[] data = ByteOps.Buffer(input);
            return (codec.DecodeWithErrors(data, ErrorPolicy(errors)), data.LongLength);
        }

        internal static string ErrorPolicy(string? errors)
        {
            if (errors == null) return "strict";
            if (errors.Contains('\0')) throw new ArgumentException("embedded null character");
            return errors;
        }
    }
}
