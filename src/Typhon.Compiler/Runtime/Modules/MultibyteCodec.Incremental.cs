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
        static JapaneseCodePage SubclassProfile(Type subclass)
        {
            object? codec = Builtins.getattr(subclass, "codec");
            return codec is MultibyteCodec adapter ? adapter.Profile
                : throw new InvalidCastException("codec is not a multibyte codec");
        }

        static string IncrementalErrors(string? errors) =>
            errors == null ? throw new InvalidCastException("errors must be a string") : MultibyteCodec.ErrorPolicy(errors);

        public class MultibyteIncrementalEncoder
        {
            readonly JapaneseCodePage _profile;
            string _errors;

            public MultibyteIncrementalEncoder(string errors = "strict")
            {
                _profile = SubclassProfile(GetType());
                _errors = IncrementalErrors(errors);
            }

            [PyNativeAllocationInitializer]
            public void __init__([PyPackedArguments] object?[] args,
                [PyKeywordArguments] IDictionary<string, object?>? kwargs = null) { }

            public string errors
            {
                get => _errors;
                set => _errors = IncrementalErrors(value);
            }

            public virtual PyBytes encode(object? input, bool final = false) =>
                new(_profile.EncodeWithErrors(Builtins.str(input), _errors));

            public virtual long getstate() => 0;

            public virtual void setstate([PyPositionalOnly] object state)
            {
                if ((object)Builtins.__index_value(state) is not 0L)
                    throw new ArgumentException("only the empty encoder state is supported");
            }

            public virtual void reset() { }
        }

        public class MultibyteIncrementalDecoder
        {
            JapaneseDecoderState _state;
            string _errors;

            public MultibyteIncrementalDecoder(string errors = "strict")
            {
                _state = new(SubclassProfile(GetType()));
                _errors = IncrementalErrors(errors);
            }

            [PyNativeAllocationInitializer]
            public void __init__([PyPackedArguments] object?[] args,
                [PyKeywordArguments] IDictionary<string, object?>? kwargs = null) { }

            public string errors
            {
                get => _errors;
                set => _errors = IncrementalErrors(value);
            }

            public virtual string decode(object input, bool final = false) =>
                _state.Decode(input, final, ref _errors);

            public virtual (PyBytes, long) getstate() => _state.GetState();
            public virtual void setstate([PyPositionalOnly] object state) => _state.SetState(state);
            public virtual void reset() => _state.Reset();
        }
    }
}
