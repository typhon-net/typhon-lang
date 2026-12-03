// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Collections.Generic;
    using System.Collections;
    using System.Runtime.CompilerServices;
    using Typhon.Runtime;

    internal static partial class _multibytecodec
    {
        public class MultibyteStreamWriter
        {
            readonly JapaneseCodePage _profile;
            string _errors;

            [PyNativeReadOnly]
            public object? stream { get; }

            public MultibyteStreamWriter(object? stream, string errors = "strict")
            {
                _errors = IncrementalErrors(errors);
                _profile = SubclassProfile(GetType());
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
                    // The native setter reads a NUL-terminated policy name. Construction rejects embedded NUL.
                    int terminator = value.IndexOf('\0');
                    _errors = terminator < 0 ? value : value[..terminator];
                }
            }

            public object? write([PyPositionalOnly] object? strobj)
            {
                WriteValue(strobj);
                return null;
            }

            public object? writelines([PyPositionalOnly] object? lines)
            {
                if (lines is PyStrEnum member) lines = member.value;
                if (lines is null or IDictionary ||
                    (lines is not (IList or ITuple or string or PyString or PyBytes or PyByteArray or PyRange or PyBigRange or global::memoryview) &&
                        !Builtins.hasattr(Builtins.__type_of(lines), "__getitem__")))
                    throw new InvalidCastException("arg must be a sequence object");

                // The native writer reevaluates the length and writes each item separately.
                for (long index = 0; index < Builtins.len(lines); index++)
                    WriteValue((object?)Builtins.__getitem(lines, index));
                return null;
            }

            // The supported Japanese profiles retain no encoder state and emit no reset bytes.
            public object? reset() => null;

            void WriteValue(object? value)
            {
                string text = value switch
                {
                    PyString textValue => textValue.Text,
                    PyStrEnum member => member.value,
                    _ => Builtins.str(value),
                };
                var encoded = new PyBytes(_profile.EncodeWithErrors(text, _errors));
                Builtins.__invoke((object?)Builtins.getattr(stream, "write"), [encoded]);
            }
        }
    }
}
