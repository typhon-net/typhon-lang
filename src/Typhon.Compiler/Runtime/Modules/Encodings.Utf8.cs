// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System.Runtime.InteropServices;
    using Typhon.Runtime;

    internal static partial class encodings
    {
        // A managed submodule, with provider-local class and function objects.
        public static class utf_8
        {
            public static readonly dynamic encode =
                PyModule.Of(typeof(codecs), "codecs").ImportAttribute("utf_8_encode")!;

            public static (string, long) decode(object input, string errors = "strict") =>
                codecs.utf_8_decode(input, errors, true);

            public class IncrementalEncoder(string errors = "strict") : codecs.IncrementalEncoder(errors)
            {
                public override dynamic? encode(object input, bool final = false) =>
                    codecs.utf_8_encode((string)input, this.errors).Item1;
            }

            public class IncrementalDecoder(string errors = "strict") : codecs.BufferedIncrementalDecoder(errors)
            {
                public override dynamic? _buffer_decode(object input, string errors, bool final) =>
                    codecs.utf_8_decode(input, errors, final);
            }

            public class StreamWriter(object? stream, [Optional, DefaultParameterValue("strict")] object? errors)
                : codecs.StreamWriter(stream, errors)
            {
                public override dynamic? encode(object? input, [Optional, DefaultParameterValue("strict")] object? errors) =>
                    codecs.utf_8_encode((string)input!, (string?)errors);
            }

            public class StreamReader(object? stream, [Optional, DefaultParameterValue("strict")] object? errors)
                : codecs.StreamReader(stream, errors)
            {
                public override dynamic? decode(object? input, [Optional, DefaultParameterValue("strict")] object? errors) =>
                    codecs.utf_8_decode(input!, (string?)errors);
            }

            public static codecs.CodecInfo getregentry() => CreateDescriptor(null);

            // The module and registry expose the same functions and classes.
            internal static codecs.CodecInfo CreateDescriptor(string? nativeIdentifier) => new(
                encode: (object)encode,
                decode: (object?)PyModule.Of(typeof(utf_8), "encodings.utf_8").ImportAttribute("decode"),
                streamreader: typeof(StreamReader), streamwriter: typeof(StreamWriter),
                incrementalencoder: typeof(IncrementalEncoder), incrementaldecoder: typeof(IncrementalDecoder),
                name: "utf-8", nativeIdentifier: nativeIdentifier);
        }
    }
}
