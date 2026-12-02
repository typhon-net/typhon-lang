// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Runtime.InteropServices;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        internal class Codec
        {
            public virtual dynamic? encode(object? input, [Optional, DefaultParameterValue("strict")] object? errors) =>
                throw new NotImplementedException();

            public virtual dynamic? decode(object? input, [Optional, DefaultParameterValue("strict")] object? errors) =>
                throw new NotImplementedException();
        }

        internal class StreamWriter : Codec
        {
            public object? stream;
            public object? errors;

            public StreamWriter(object? stream, [Optional, DefaultParameterValue("strict")] object? errors)
            {
                this.stream = stream;
                this.errors = errors;
            }

            public virtual object? write(object? value)
            {
                object? encoded = Builtins.__invoke((object?)Builtins.getattr(this, "encode"), [value, errors]);
                object?[] pair = Builtins.__unpack_items(Builtins.__iter_dyn(encoded), 2);
                Builtins.__invoke((object?)Builtins.getattr(stream, "write"), [pair[0]]);
                return null;
            }

            public object? writelines(object? lines)
            {
                Builtins.__invoke((object?)Builtins.getattr(this, "write"), [Builtins.join("", lines)]);
                return null;
            }

            public virtual object? reset() => null;

            public object? seek(object? offset, [Optional, DefaultParameterValue(0L)] object? whence)
            {
                Builtins.__invoke((object?)Builtins.getattr(stream, "seek"), [offset, whence]);
                if (Builtins.eq(whence, 0L) && Builtins.eq(offset, 0L))
                    Builtins.__invoke((object?)Builtins.getattr(this, "reset"), []);
                return null;
            }

            public object? __getattr__(string name) => Builtins.getattr(stream, name);
            public StreamWriter __enter__() => this;
            public object? __exit__(object? type, object? value, object? traceback)
            {
                Builtins.__invoke((object?)Builtins.getattr(stream, "close"), []);
                return null;
            }
        }
    }
}
