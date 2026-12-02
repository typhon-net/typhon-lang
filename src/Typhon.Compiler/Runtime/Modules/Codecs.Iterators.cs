// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Collections.Generic;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        public static PyIterator<PyBytes> iterencode(object? iterator, string encoding, string errors = "strict",
            [PyKeywordArguments] IDictionary<string, object?>? kwargs = null)
        {
            return new PyIterator<PyBytes>(Encode().GetEnumerator());

            IEnumerable<PyBytes> Encode()
            {
                var factory = getincrementalencoder(encoding);
                var encoder = kwargs is { Count: > 0 }
                    ? (IncrementalUnicodeEncoder)Builtins.__invoke_kw(factory, [errors], kwargs)
                    : factory(errors);
                foreach (object? item in Builtins.__iter_dyn(iterator))
                {
                    string text = item switch
                    {
                        string value => value,
                        PyString value => value.Text,
                        PyStrEnum value => value.value,
                        _ => throw new InvalidCastException("encoder input must be str"),
                    };
                    PyBytes result = encoder.encode(text);
                    if (result.Count != 0) yield return result;
                }
                PyBytes final = encoder.encode("", true);
                if (final.Count != 0) yield return final;
            }
        }

        public static PyIterator<string> iterdecode(object? iterator, string encoding, string errors = "strict",
            [PyKeywordArguments] IDictionary<string, object?>? kwargs = null)
        {
            return new PyIterator<string>(Decode().GetEnumerator());

            IEnumerable<string> Decode()
            {
                var factory = getincrementaldecoder(encoding);
                var decoder = kwargs is { Count: > 0 }
                    ? (IncrementalDecoder)Builtins.__invoke_kw(factory, [errors], kwargs)
                    : factory(errors);
                foreach (object? item in Builtins.__iter_dyn(iterator))
                {
                    string result = decoder.decode(item!);
                    if (result.Length != 0) yield return result;
                }
                string final = decoder.decode(PyBytes.Empty, true);
                if (final.Length != 0) yield return final;
            }
        }
    }
}
