// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable

namespace Typhon.Stdlib
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Numerics;
    using System.Runtime.CompilerServices;
    using System.Text;
    using System.Text.Json;
    using System.Text.RegularExpressions;
    using Typhon.Runtime;

    internal static partial class json
    {
        static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        static object? ReadWithSystemTextJson(string text)
        {
            int capacity = Encoding.UTF8.GetMaxByteCount(text.Length);
            byte[]? rented = null;
            Span<byte> encodingBuffer = capacity <= 768 ? stackalloc byte[capacity] : (rented = ArrayPool<byte>.Shared.Rent(capacity));
            try
            {
                bool replacedSurrogates = false;
                int length;
                try { length = StrictUtf8.GetBytes(text, encodingBuffer); }
                catch (EncoderFallbackException)
                {
                    // Replacement occupies one UTF-16 code unit, just like the original lone surrogate.
                    length = Encoding.UTF8.GetBytes(text, encodingBuffer);
                    replacedSurrogates = true;
                }

                Span<byte> utf8 = encodingBuffer[..length];
                var reader = new JsonValueReader(utf8, text, replacedSurrogates);
                try { return reader.ReadDocument(); }
                catch (JsonException)
                {
                    var constants = NormalizeFloatConstants(utf8);
                    if (constants == null) throw reader.PythonError();

                    reader = new JsonValueReader(utf8, text, replacedSurrogates, constants);
                    try { return reader.ReadDocument(); }
                    catch (JsonException) { throw reader.PythonError(); }
                }
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }

        // Python accepts these three bare constants. Replace each with a valid number and
        // padding so that the JSON reader's offsets still locate tokens in the original text.
        static Dictionary<int, (int Length, double Value)>? NormalizeFloatConstants(Span<byte> utf8)
        {
            if (utf8.IndexOfAny((byte)'N', (byte)'I') < 0) return null;
            Dictionary<int, (int, double)>? constants = null;
            bool inString = false;
            byte previous = 0;
            for (int i = 0; i < utf8.Length; i++)
            {
                byte current = utf8[i];
                if (current == '"')
                {
                    inString = !inString;
                    previous = current;
                    continue;
                }
                if (inString)
                {
                    if (current == '\\') i++;
                    continue;
                }
                if (IsJsonWhitespace((char)current)) continue;
                if (previous is 0 or (byte)'[' or (byte)',' or (byte)':')
                {
                    var remaining = utf8[i..];
                    (int length, double value) = current switch
                    {
                        (byte)'N' when remaining.StartsWith("NaN"u8) => (3, double.NaN),
                        (byte)'I' when remaining.StartsWith("Infinity"u8) => (8, double.PositiveInfinity),
                        (byte)'-' when remaining.StartsWith("-Infinity"u8) => (9, double.NegativeInfinity),
                        _ => (0, 0d),
                    };
                    if (length != 0)
                    {
                        (constants ??= new Dictionary<int, (int, double)>()).Add(i, (length, value));
                        remaining[0] = (byte)'0';
                        remaining[1..length].Fill((byte)' ');
                        i += length - 1;
                    }
                }
                previous = current;
            }
            return constants;
        }

        static bool IsJsonWhitespace(char value) => value is ' ' or '\t' or '\n' or '\r';

        enum ExpectedJsonToken { RootValue, ArrayValue, ArrayNext, ObjectProperty, ObjectNext, PropertyValue, End }

        // Remember the first few property tokens at their positions across sibling objects.
        // The source spans are already validated by Utf8JsonReader.
        readonly record struct CachedProperty(int Offset, int Length, string? Name);
        [InlineArray(8)] struct CachedProperties { CachedProperty _first; }

        ref struct JsonValueReader
        {
            static readonly Regex NumberPrefix = new Regex(@"\G-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?", RegexOptions.CultureInvariant);
            readonly ReadOnlySpan<byte> _utf8;
            readonly string _text;
            readonly bool _replacedSurrogates;
            readonly Dictionary<int, (int Length, double Value)>? _constants;
            Utf8JsonReader _reader;
            ExpectedJsonToken _expected;
            int _readFrom;
            int _lastConstantEnd;

            public JsonValueReader(ReadOnlySpan<byte> utf8, string text, bool replacedSurrogates,
                Dictionary<int, (int Length, double Value)>? constants = null)
            {
                _utf8 = utf8;
                _text = text;
                _replacedSurrogates = replacedSurrogates;
                _constants = constants;
                _reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = int.MaxValue });
            }

            bool Read(ExpectedJsonToken expected)
            {
                _expected = expected;
                _readFrom = Math.Max((int)_reader.BytesConsumed, _lastConstantEnd);
                return _reader.Read();
            }

            public object? ReadDocument()
            {
                Read(ExpectedJsonToken.RootValue);
                object? value = ReadCurrentValue();
                Read(ExpectedJsonToken.End);
                return value;
            }

            object? ReadCurrentValue(scoped Span<CachedProperty> previous = default) => _reader.TokenType switch
            {
                JsonTokenType.StartArray => ReadContainer(array: true),
                JsonTokenType.StartObject => ReadContainer(array: false, previous),
                JsonTokenType.String => ReadString(),
                JsonTokenType.Number => ReadNumber(),
                JsonTokenType.True => true,
                JsonTokenType.False => false,
                JsonTokenType.Null => null,
                _ => throw new InvalidOperationException("Expected a JSON value."),
            };

            object ReadContainer(bool array, scoped Span<CachedProperty> previous = default)
            {
                // Deep documents are allowed, subject to the managed thread's available stack.
                if (_reader.CurrentDepth > 64 && !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                    throw new RecursionError("maximum recursion depth exceeded while decoding a JSON value");
                return array ? ReadArray() : ReadObject(previous);
            }

            List<object?> ReadArray()
            {
                var list = new List<object?>();
                var expected = ExpectedJsonToken.ArrayValue;
                CachedProperties previous = default;
                while (Read(expected) && _reader.TokenType != JsonTokenType.EndArray)
                {
                    list.Add(ReadCurrentValue(previous));
                    expected = ExpectedJsonToken.ArrayNext;
                }
                return list;
            }

            OrderedDictionary<string, object?> ReadObject(scoped Span<CachedProperty> previous)
            {
                if (!Read(ExpectedJsonToken.ObjectProperty) || _reader.TokenType == JsonTokenType.EndObject)
                    return new OrderedDictionary<string, object?>();
                var dictionary = new OrderedDictionary<string, object?>(4);
                int keyIndex = 0;
                do
                {
                    string key = !_replacedSurrogates && keyIndex < previous.Length
                        ? ReadCachedProperty(ref previous[keyIndex]) : ReadString();
                    keyIndex++;
                    Read(ExpectedJsonToken.PropertyValue);
                    dictionary[key] = ReadCurrentValue();
                } while (Read(ExpectedJsonToken.ObjectNext) && _reader.TokenType != JsonTokenType.EndObject);
                return dictionary;
            }

            string ReadCachedProperty(ref CachedProperty previous)
            {
                var token = _reader.ValueSpan;
                if (previous.Name != null && token.SequenceEqual(_utf8.Slice(previous.Offset, previous.Length)))
                    return previous.Name;
                string name = ReadString();
                previous = new CachedProperty((int)_reader.TokenStartIndex + 1, token.Length, name);
                return name;
            }

            object ReadNumber()
            {
                int start = (int)_reader.TokenStartIndex;
                if (_constants != null && _constants.TryGetValue(start, out var constant))
                {
                    _lastConstantEnd = start + constant.Length;
                    return constant.Value;
                }
                if (_reader.TryGetInt64(out long integer)) return integer;
                ReadOnlySpan<byte> raw = _reader.ValueSpan;
                if (raw.IndexOfAny((byte)'.', (byte)'e', (byte)'E') >= 0) return double.Parse(raw, CultureInfo.InvariantCulture);
                return BigInteger.Parse(Encoding.ASCII.GetString(raw), CultureInfo.InvariantCulture);
            }

            string ReadString()
            {
                if (_replacedSurrogates && _reader.ValueSpan.IndexOf("\uFFFD"u8) >= 0)
                    return ReadStringWithSurrogates();
                if (!_reader.ValueIsEscaped) return _reader.GetString()!;
                try { return _reader.GetString()!; }
                catch (InvalidOperationException) { return ReadStringWithSurrogates(); }
            }

            string ReadStringWithSurrogates()
            {
                // Utf8JsonReader has validated the token. Recover the original UTF-16
                // spelling when a literal or escaped lone surrogate cannot be transcoded.
                int start = Encoding.UTF8.GetCharCount(_utf8[..(int)_reader.TokenStartIndex]) + 1;
                int length = Encoding.UTF8.GetCharCount(_reader.ValueSpan);
                ReadOnlySpan<char> raw = _text.AsSpan(start, length);
                if (!_reader.ValueIsEscaped) return raw.ToString();

                var decoded = new StringBuilder(length);
                while (!raw.IsEmpty)
                {
                    int escape = raw.IndexOf('\\');
                    if (escape < 0) { decoded.Append(raw); break; }
                    decoded.Append(raw[..escape]);
                    char escaped = raw[escape + 1];
                    raw = raw[(escape + 2)..];
                    if (escaped == 'u')
                    {
                        decoded.Append((char)ushort.Parse(raw[..4], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                        raw = raw[4..];
                    }
                    else
                        decoded.Append(escaped switch { 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => escaped });
                }
                return decoded.ToString();
            }

            // Read() rejected the input. Its previous token boundary and the expected role
            // identify the Python diagnostic without depending on localized .NET messages.
            public Exception PythonError()
            {
                int at = SkipWhitespace(Encoding.UTF8.GetCharCount(_utf8[.._readFrom]));
                if (_expected == ExpectedJsonToken.End) return Error("Extra data", at);
                if (_expected is ExpectedJsonToken.ArrayNext or ExpectedJsonToken.ObjectNext)
                {
                    if (at == _text.Length || _text[at] != ',') return Error("Expecting ',' delimiter", at);
                    int comma = at;
                    at = SkipWhitespace(at + 1);
                    bool array = _expected == ExpectedJsonToken.ArrayNext;
                    if (at < _text.Length && _text[at] == (array ? ']' : '}'))
                        return Error(array ? "Illegal trailing comma before end of array" : "Illegal trailing comma before end of object", comma);
                }

                bool property = _expected is ExpectedJsonToken.ObjectProperty or ExpectedJsonToken.ObjectNext;
                char current = at < _text.Length ? _text[at] : '\0';
                if (current == '"') return InvalidString(at, property);
                if (property) return Error("Expecting property name enclosed in double quotes", at);
                if (current == '-' || char.IsAsciiDigit(current))
                {
                    Match prefix = NumberPrefix.Match(_text, at);
                    if (prefix.Success) return AfterValue(prefix.Index + prefix.Length);
                }
                return Error("Expecting value", at);
            }

            Exception InvalidString(int quote, bool property)
            {
                for (int i = quote + 1; i < _text.Length; i++)
                {
                    char current = _text[i];
                    if (current == '"')
                        return property ? Error("Expecting ':' delimiter", SkipWhitespace(i + 1)) : AfterValue(i + 1);
                    if (current < ' ') return Error("Invalid control character at", i);
                    if (current != '\\') continue;
                    if (++i == _text.Length) break;
                    char escape = _text[i];
                    if (escape == 'u')
                    {
                        if (i + 4 >= _text.Length || !ushort.TryParse(_text.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
                            return Error("Invalid \\uXXXX escape", i);
                        i += 4;
                    }
                    else if (escape is not ('"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't'))
                        return Error("Invalid \\escape", i - 1);
                }
                return Error("Unterminated string starting at", quote);
            }

            Exception AfterValue(int offset) => Error(
                _expected == ExpectedJsonToken.RootValue ? "Extra data" : "Expecting ',' delimiter", SkipWhitespace(offset));

            int SkipWhitespace(int index)
            {
                while (index < _text.Length && IsJsonWhitespace(_text[index])) index++;
                return index;
            }

            JSONDecodeError Error(string message, int offset)
            {
                int position = 0;
                foreach (var _ in _text.AsSpan(0, offset).EnumerateRunes()) position++;
                return new JSONDecodeError(message, _text, position);
            }
        }
    }
}
