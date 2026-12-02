// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using Typhon.Runtime;

    internal static partial class codecs
    {
        public static (PyBytes, long) utf_8_encode([PyPositionalOnly] string input, [PyPositionalOnly] string? errors = null) =>
            (Builtins.encode(input, "utf-8", errors ?? "strict"), Builtins.len(input));

        public static (string, long) utf_8_decode([PyPositionalOnly] object input, [PyPositionalOnly] string? errors = null,
            [PyPositionalOnly] bool final = false)
        {
            var decoded = DecodeUtf8Frame(ByteOps.Buffer(input), final, errors ?? "strict");
            return (decoded.Text, decoded.Consumed);
        }
    }
}
