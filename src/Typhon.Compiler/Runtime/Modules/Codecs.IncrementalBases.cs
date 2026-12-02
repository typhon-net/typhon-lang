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
        internal class IncrementalEncoder(string errors = "strict")
        {
            public string errors = errors;
            public string buffer = "";
            public virtual dynamic? encode(object input, bool final = false) => throw new NotImplementedException();
            public virtual object? reset() => null;
            public virtual long getstate() => 0;
            public virtual object? setstate(object state) => null;
        }

        internal class BufferedIncrementalDecoder(string errors = "strict") : IncrementalDecoder(errors)
        {
            public PyBytes buffer = PyBytes.Empty;

            public virtual dynamic? _buffer_decode(object input, string errors, bool final) =>
                throw new NotImplementedException();

            public override string decode(object input, bool final = false)
            {
                var next = input as PyBytes ?? new PyBytes(ByteOps.Buffer(input));
                PyBytes data = buffer.Count == 0 ? next : next.Count == 0 ? buffer : buffer + next;
                object? result = Builtins.__invoke((object?)Builtins.getattr(this, "_buffer_decode"), [data, errors, final]);
                object?[] pair = Builtins.__unpack_items(Builtins.__iter_dyn(result), 2);
                long consumed = (long)PyArgs.ConvertArgument(pair[1], typeof(long))!;
                buffer = consumed == data.Count ? PyBytes.Empty : consumed == 0 ? data : data.Slice(consumed, null);
                return (string)pair[0]!;
            }

            public override void reset() => buffer = PyBytes.Empty;
            public override (PyBytes, long) getstate() => (buffer, 0);
            public override void setstate(object state) => buffer = (PyBytes)Builtins.__getitem(state, 0L);
        }
    }
}
