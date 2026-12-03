// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable

namespace Typhon.Runtime
{
    using Typhon.Stdlib;

    // Registry class objects, without publishing an encodings submodule.
    internal static class JapaneseIncrementalFactories
    {
        internal static class Cp932
        {
            internal sealed class IncrementalEncoder : codecs.IncrementalJapaneseEncoder
            {
                public IncrementalEncoder(string errors = "strict") : base(JapaneseCodePage.Cp932, errors) { }
            }

            internal sealed class IncrementalDecoder : codecs.IncrementalJapaneseDecoder
            {
                public IncrementalDecoder(string errors = "strict") : base(JapaneseCodePage.Cp932, errors) { }
            }
        }

        internal static class ShiftJis
        {
            internal sealed class IncrementalEncoder : codecs.IncrementalJapaneseEncoder
            {
                public IncrementalEncoder(string errors = "strict") : base(JapaneseCodePage.ShiftJis, errors) { }
            }

            internal sealed class IncrementalDecoder : codecs.IncrementalJapaneseDecoder
            {
                public IncrementalDecoder(string errors = "strict") : base(JapaneseCodePage.ShiftJis, errors) { }
            }
        }
    }
}
