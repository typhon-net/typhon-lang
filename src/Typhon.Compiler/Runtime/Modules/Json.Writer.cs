// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable

namespace Typhon.Stdlib
{
    using System;
    using System.Buffers;
    using System.Collections;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;
    using System.Runtime.CompilerServices;
    using System.Text;
    using System.Text.Encodings.Web;
    using System.Text.Json;
    using Typhon.Runtime;

    internal static partial class json
    {
        const int MaxRetainedBufferCapacity = 64 * 1024;

        [ThreadStatic] static PythonJsonEncoder? _jsonEncoder;

        static string WriteWithSystemTextJson(object? value, bool skipKeys, bool ensureAscii, bool checkCircular,
            bool allowNan, string? indent, string itemSeparator, string keySeparator, object? defaultValue, bool sortKeys)
        {
            // A default callback can call dumps again. Lease a separate writer for each active call.
            var encoder = _jsonEncoder ?? new PythonJsonEncoder();
            _jsonEncoder = null;
            try
            {
                return encoder.Encode(value, skipKeys, ensureAscii, checkCircular, allowNan, indent, itemSeparator,
                    keySeparator, defaultValue, sortKeys);
            }
            finally
            {
                if (encoder.Reset()) _jsonEncoder = encoder;
                else encoder.Dispose();
            }
        }

        static void WritePythonFloat(Utf8JsonWriter writer, double number, bool allowNan)
        {
            // Ordinary nonintegral floats share the BCL's shortest fixed-point spelling.
            double magnitude = Math.Abs(number);
            if (magnitude is >= 1e-4 and < 1e15 && Math.Truncate(number) != number)
                writer.WriteNumberValue(number);
            else
                writer.WriteRawValue(PythonFloatText(number, allowNan), skipInputValidation: true);
        }

        static string PythonFloatText(double number, bool allowNan)
        {
            if (double.IsFinite(number)) return Builtins.str(number);
            if (!allowNan) throw new ArgumentException("Out of range float values are not JSON compliant: " + Builtins.repr(number));
            return double.IsNaN(number) ? "NaN" : number > 0 ? "Infinity" : "-Infinity";
        }

        // Optimize the BCL span range check from its first use to avoid tier-zero boxing.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        static bool HasLoneSurrogate(string text)
        {
            int first = text.AsSpan().IndexOfAnyInRange('\ud800', '\udfff');
            if (first < 0) return false;
            for (int i = first; i < text.Length; i++)
            {
                if (!char.IsSurrogate(text[i])) continue;
                if (!char.IsSurrogatePair(text, i)) return true;
                i++;
            }
            return false;
        }

        sealed class PythonJsonEncoder : IDisposable
        {
            readonly ArrayBufferWriter<byte> _output = new ArrayBufferWriter<byte>(256);
            readonly StringBuilder _formatting = new StringBuilder();
            readonly Utf8JsonWriter _writer;
            HashSet<object>? _active;
            bool _skipKeys, _checkCircular, _allowNan, _sortKeys;
            object? _defaultValue;
            int _stringOrdinal;
            Dictionary<int, string>? _surrogateStrings;

            public PythonJsonEncoder()
            {
                _writer = new Utf8JsonWriter(_output, new JsonWriterOptions
                {
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    MaxDepth = int.MaxValue,
                    // The adapter pairs each emitted container and generates raw tokens only for numbers.
                    SkipValidation = true,
                });
            }

            public string Encode(object? value, bool skipKeys, bool ensureAscii, bool checkCircular, bool allowNan,
                string? indent, string itemSeparator, string keySeparator, object? defaultValue, bool sortKeys)
            {
                if (!TrySerialize(value, skipKeys, checkCircular, allowNan, defaultValue, sortKeys))
                {
                    _skipKeys = skipKeys;
                    _checkCircular = checkCircular;
                    _allowNan = allowNan;
                    _defaultValue = defaultValue;
                    _sortKeys = sortKeys;
                    Write(value, 0);
                    _writer.Flush();
                }
                return FormatPythonJson(_output.WrittenSpan, ensureAscii, indent, itemSeparator, keySeparator,
                    _surrogateStrings, _formatting);
            }

            bool TrySerialize(object? value, bool skipKeys, bool checkCircular, bool allowNan, object? defaultValue, bool sortKeys)
            {
                if (skipKeys || !checkCircular || !allowNan || defaultValue != null || sortKeys ||
                    !JsonSerializer.IsReflectionEnabledByDefault || !RuntimeFeature.IsDynamicCodeSupported)
                    return false;

                try
                {
                    JsonSerializer.Serialize(_writer, value, PythonSerializer.Options);
                    var tokens = _output.WrittenSpan;
                    // The stock converter writes {} for a bare System.Object. Validate ambiguous
                    // nested objects using the Python writer. An empty root dictionary is known.
                    if (tokens.Length == 2 ? value?.GetType() != typeof(object) : tokens.IndexOf("{}"u8) < 0)
                        return true;
                }
                // Unsupported types, surrogate strings, and depth or cycle errors need Python handling.
                catch (NotSupportedException) { }
                catch (JsonException) { }
                _writer.Reset();
                _output.Clear();
                return false;
            }

            public bool Reset()
            {
                _writer.Reset();
                if (_output.Capacity > MaxRetainedBufferCapacity || _formatting.Capacity > MaxRetainedBufferCapacity) return false;
                _output.Clear();
                _formatting.Clear();
                _active?.Clear();
                _surrogateStrings = null;
                _stringOrdinal = 0;
                _defaultValue = null;
                return true;
            }

            public void Dispose() => _writer.Dispose();

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void Write(object? value, int depth)
            {
                if (depth > 64 && !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                    throw new RecursionError("maximum recursion depth exceeded while encoding a JSON object");
                switch (value)
                {
                    case null: _writer.WriteNullValue(); return;
                    case string text: WriteString(text, property: false); return;
                    case char character: WriteString(character.ToString(), property: false); return;
                    case bool boolean: _writer.WriteBooleanValue(boolean); return;
                    case long number: _writer.WriteNumberValue(number); return;
                    case double number: WritePythonFloat(_writer, number, _allowNan); return;
                    case int number: _writer.WriteNumberValue(number); return;
                    case uint number: _writer.WriteNumberValue(number); return;
                    case ulong number: _writer.WriteNumberValue(number); return;
                    case short number: _writer.WriteNumberValue((int)number); return;
                    case ushort number: _writer.WriteNumberValue((int)number); return;
                    case byte number: _writer.WriteNumberValue((int)number); return;
                    case sbyte number: _writer.WriteNumberValue((int)number); return;
                    case float number: WritePythonFloat(_writer, number, _allowNan); return;
                    case decimal number: _writer.WriteNumberValue(number); return;
                    case BigInteger number: _writer.WriteRawValue(number.ToString(CultureInfo.InvariantCulture), skipInputValidation: true); return;
                    case Enum number: _writer.WriteNumberValue(Convert.ToInt64(number, CultureInfo.InvariantCulture)); return;
                }

                if (!_checkCircular)
                {
                    WriteComposite(value, depth);
                    return;
                }
                var active = _active ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                if (!active.Add(value)) throw new ArgumentException("Circular reference detected");
                try { WriteComposite(value, depth); }
                finally { active.Remove(value); }
            }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void WriteComposite(object value, int depth)
            {
                var type = value.GetType();
                if (!_sortKeys && _defaultValue == null && type == typeof(OrderedDictionary<string, object?>))
                {
                    _writer.WriteStartObject();
                    foreach (var (key, child) in (OrderedDictionary<string, object?>)value)
                    {
                        WriteString(key, property: true);
                        Write(child, depth + 1);
                    }
                    _writer.WriteEndObject();
                    return;
                }
                if (value is IDictionary)
                {
                    WriteDictionary(Builtins.ReadDictItems(value).ToList(), depth);
                    return;
                }
                if (_defaultValue == null && value is IReadOnlyList<object?> list &&
                    type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                {
                    _writer.WriteStartArray();
                    for (int i = 0; i < list.Count; i++) Write(list[i], depth + 1);
                    _writer.WriteEndArray();
                    return;
                }
                if (value is ITuple tuple)
                {
                    _writer.WriteStartArray();
                    for (int i = 0; i < tuple.Length; i++) Write(tuple[i], depth + 1);
                    _writer.WriteEndArray();
                    return;
                }

                var interfaces = type.GetInterfaces();
                if (interfaces.Any(i => i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(ISet<>) ||
                    i.GetGenericTypeDefinition() == typeof(IReadOnlySet<>)))) throw NotSerializable(value);
                if (value is IEnumerable entries && interfaces.Any(i => i.IsGenericType &&
                    i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)))
                {
                    var items = new List<KeyValuePair<object, object?>>();
                    foreach (dynamic item in entries) items.Add(new(PyNoneDictKey.Read((object)item.Key), (object?)item.Value));
                    WriteDictionary(items, depth);
                    return;
                }
                if (value is IEnumerable sequence)
                {
                    _writer.WriteStartArray();
                    foreach (object? item in sequence.Cast<object?>().ToList()) Write(item, depth + 1);
                    _writer.WriteEndArray();
                    return;
                }
                if (_defaultValue != null)
                {
                    Write((object?)((dynamic)_defaultValue)(value), depth + 1);
                    return;
                }
                throw NotSerializable(value);
            }

            void WriteDictionary(List<KeyValuePair<object, object?>> items, int depth)
            {
                if (_sortKeys)
                    items = items.OrderBy(item => item.Key, Comparer<object>.Create((left, right) => Builtins.compare(left, right))).ToList();

                _writer.WriteStartObject();
                foreach (var (key, child) in items)
                {
                    string? name = key switch
                    {
                        null => "null",
                        string text => text,
                        bool boolean => boolean ? "true" : "false",
                        double number => PythonFloatText(number, _allowNan),
                        float number => PythonFloatText(number, _allowNan),
                        long or int or short or byte or sbyte or ushort or uint or ulong or BigInteger => Convert.ToString(key, CultureInfo.InvariantCulture),
                        _ => null,
                    };
                    if (name == null)
                    {
                        if (_skipKeys) continue;
                        throw new InvalidCastException($"keys must be str, int, float, bool or None, not {key.GetType().Name}");
                    }
                    WriteString(name, property: true);
                    Write(child, depth + 1);
                }
                _writer.WriteEndObject();
            }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void WriteString(string text, bool property)
            {
                // System.Text.Json encodes Unicode scalars. Preserve Python's isolated surrogate code units separately.
                if (HasLoneSurrogate(text))
                {
                    (_surrogateStrings ??= new Dictionary<int, string>()).Add(_stringOrdinal, text);
                    text = "";
                }
                _stringOrdinal++;
                if (property) _writer.WritePropertyName(text);
                else _writer.WriteStringValue(text);
            }

            static Exception NotSerializable(object value)
            {
                string name = value.GetType().Name;
                if (value is ISet<object> || name.StartsWith("HashSet", StringComparison.Ordinal)) name = "set";
                else if (name.StartsWith("frozenset", StringComparison.Ordinal)) name = "frozenset";
                int tick = name.IndexOf('`');
                return new InvalidCastException($"Object of type {(tick > 0 ? name[..tick] : name)} is not JSON serializable");
            }
        }
    }
}
