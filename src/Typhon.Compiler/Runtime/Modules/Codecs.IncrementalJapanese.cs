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
        internal class IncrementalJapaneseEncoder(JapaneseCodePage codec, string errors = "strict")
            : IncrementalEncoder(errors)
        {
            public override dynamic? encode(object input, bool final = false)
            {
                string text = input switch
                {
                    string value => value,
                    PyString value => value.Text,
                    PyStrEnum member => member.value,
                    _ => throw new InvalidCastException("a string is required"),
                };
                return new PyBytes(codec.EncodeWithErrors(text, this.errors));
            }
        }

        internal class IncrementalJapaneseDecoder(JapaneseCodePage codec, string errors = "strict")
            : IncrementalDecoder(errors)
        {
            JapaneseDecoderState _state = new(codec);

            public override string decode(object input, bool final = false) =>
                _state.Decode(input, final, ref this.errors);

            public override (PyBytes, long) getstate() => _state.GetState();
            public override void setstate(object state) => _state.SetState(state);
            public override void reset() => _state.Reset();
        }
    }
}
