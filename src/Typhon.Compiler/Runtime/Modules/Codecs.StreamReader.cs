// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System.Collections;
    using System.Collections.Generic;
    using System.Runtime.InteropServices;
    using Typhon.Runtime;

    internal static partial class codecs
    {
        internal class StreamReader : Codec, IEnumerable<string>, IEnumerator<string>
        {
            public object? stream;
            public object? errors;
            public PyBytes bytebuffer = PyBytes.Empty;
            public string charbuffer = "";
            public object? linebuffer;
            public readonly string _empty_charbuffer = "";

            public StreamReader(object? stream, [Optional, DefaultParameterValue("strict")] object? errors)
            {
                this.stream = stream;
                this.errors = errors;
            }

            (string Text, long Consumed) DecodeBuffer(PyBytes bytes)
            {
                object? result = Builtins.__invoke((object?)Builtins.getattr(this, "decode"), [bytes, errors]);
                object?[] pair = Builtins.__unpack_items(Builtins.__iter_dyn(result), 2);
                return ((string)pair[0]!, (long)PyArgs.ConvertArgument(pair[1], typeof(long))!);
            }

            public virtual string read(long size = -1, long chars = -1, bool firstline = false)
            {
                if (linebuffer != null && Builtins.truthy(linebuffer))
                {
                    charbuffer = Builtins.join(_empty_charbuffer, linebuffer);
                    linebuffer = null;
                }
                if (chars < 0) chars = size;
                while (chars < 0 || Builtins.len(charbuffer) < chars)
                {
                    object? read = Builtins.getattr(stream, "read");
                    object? result = Builtins.__invoke(read, size < 0 ? [] : [size]);
                    var fresh = result as PyBytes ?? new PyBytes(ByteOps.Buffer(result));
                    PyBytes data = bytebuffer.Count == 0 ? fresh : fresh.Count == 0 ? bytebuffer : bytebuffer + fresh;
                    if (data.Count == 0) break;
                    (string text, long consumed) decoded;
                    try
                    {
                        decoded = DecodeBuffer(data);
                    }
                    catch (UnicodeDecodeError error)
                    {
                        if (!firstline) throw;
                        decoded = DecodeBuffer(data.Slice(null, error.start));
                        if (Builtins.splitlines(decoded.text, true).Count <= 1) throw;
                    }
                    bytebuffer = decoded.consumed == data.Count ? PyBytes.Empty :
                        decoded.consumed == 0 ? data : data.Slice(decoded.consumed, null);
                    charbuffer += decoded.text;
                    if (fresh.Count == 0) break;
                }
                if (chars < 0)
                {
                    string result = charbuffer;
                    charbuffer = _empty_charbuffer;
                    return result;
                }
                string prefix = Builtins.slice(charbuffer, null, chars);
                charbuffer = Builtins.slice(charbuffer, chars, null);
                return prefix;
            }

            public virtual object? reset()
            {
                bytebuffer = PyBytes.Empty;
                charbuffer = _empty_charbuffer;
                linebuffer = null;
                return null;
            }

            string ReadLineChunk(long size, bool firstline = false, long? chars = null)
            {
                var keywords = new Dictionary<string, object?> { ["firstline"] = firstline };
                if (chars != null) keywords["chars"] = chars.Value;
                return (string)Builtins.__invoke_kw((object?)Builtins.getattr(this, "read"), [size], keywords)!;
            }

            public virtual string readline([Optional, DefaultParameterValue(null)] object? size, bool keepends = true)
            {
                if (linebuffer is List<string> cached && cached.Count > 0)
                {
                    string result = cached[0];
                    cached.RemoveAt(0);
                    if (cached.Count == 1) { charbuffer = cached[0]; linebuffer = null; }
                    return keepends ? result : Builtins.splitlines(result)[0];
                }
                long readsize = size == null ? 72 : (long)PyArgs.ConvertArgument(size, typeof(long))!;
                if (readsize == 0) readsize = 72;
                string line = _empty_charbuffer;
                while (true)
                {
                    string data = ReadLineChunk(readsize, firstline: true);
                    if (data.EndsWith("\r", System.StringComparison.Ordinal)) data += ReadLineChunk(1, chars: 1);
                    line += data;
                    List<string> lines = Builtins.splitlines(line, true);
                    if (lines.Count > 1)
                    {
                        line = lines[0];
                        lines.RemoveAt(0);
                        if (lines.Count > 1)
                        {
                            lines[^1] += charbuffer;
                            linebuffer = lines;
                            charbuffer = null!;
                        }
                        else charbuffer = lines[0] + charbuffer;
                        return keepends ? line : Builtins.splitlines(line)[0];
                    }
                    if (lines.Count == 1)
                    {
                        string withoutEnd = Builtins.splitlines(lines[0])[0];
                        if (lines[0] != withoutEnd) return keepends ? lines[0] : withoutEnd;
                    }
                    if (data.Length == 0 || size != null)
                        return line.Length > 0 && !keepends ? Builtins.splitlines(line)[0] : line;
                    if (readsize < 8000) readsize *= 2;
                }
            }

            public virtual List<string> readlines([Optional, DefaultParameterValue(null)] object? sizehint, bool keepends = true)
            {
                string data = (string)Builtins.__invoke((object?)Builtins.getattr(this, "read"), [])!;
                return Builtins.splitlines(data, keepends);
            }

            public object? seek(object? offset, [Optional, DefaultParameterValue(0L)] object? whence)
            {
                Builtins.__invoke((object?)Builtins.getattr(stream, "seek"), [offset, whence]);
                Builtins.__invoke((object?)Builtins.getattr(this, "reset"), []);
                return null;
            }

            public StreamReader __iter__() => this;
            public string __next__()
            {
                string line = (string)Builtins.__invoke((object?)Builtins.getattr(this, "readline"), [])!;
                return line.Length != 0 ? line : throw new StopIteration();
            }
            string _current = "";
            public string Current => _current;
            object IEnumerator.Current => Current;
            public bool MoveNext()
            {
                try { _current = __next__(); return true; }
                catch (StopIteration) { _current = ""; return false; }
            }
            public IEnumerator<string> GetEnumerator() => this;
            IEnumerator IEnumerable.GetEnumerator() => this;
            void IEnumerator.Reset() => throw new System.NotSupportedException();
            public void Dispose() { }

            public object? __getattr__(string name) => Builtins.getattr(stream, name);

            public object? close()
            {
                return Builtins.__invoke((object?)Builtins.getattr(stream, "close"), []);
            }

            public StreamReader __enter__() => this;
            public object? __exit__(object? type, object? value, object? traceback)
            {
                Builtins.__invoke((object?)Builtins.getattr(stream, "close"), []);
                return null;
            }
        }
    }
}
