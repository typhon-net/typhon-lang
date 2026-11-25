// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Numerics;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Text.Json.Serialization.Metadata;

    internal static partial class json
    {
        static class PythonSerializer
        {
            internal static readonly JsonSerializerOptions Options = new()
            {
                TypeInfoResolver = new PythonJsonTypeResolver(),
                Converters =
                {
                    new PythonJsonStringConverter(),
                    new PythonJsonNumberConverter<double>((writer, value) => WritePythonFloat(writer, value, true)),
                    new PythonJsonNumberConverter<float>((writer, value) => WritePythonFloat(writer, value, true)),
                    new PythonJsonNumberConverter<BigInteger>((writer, value) =>
                        writer.WriteRawValue(value.ToString(CultureInfo.InvariantCulture), skipInputValidation: true)),
                },
            };
        }

        sealed class PythonJsonTypeResolver : IJsonTypeInfoResolver
        {
            readonly DefaultJsonTypeInfoResolver _framework = new();

            // Restrict reflection to Python's data shapes, before inspecting user types or their converters.
            public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
                IsSupported(type) ? _framework.GetTypeInfo(type, options) : null;

            static bool IsSupported(Type type)
            {
                if (type == typeof(object) || type == typeof(string) || type == typeof(bool) ||
                    type == typeof(long) || type == typeof(int) || type == typeof(uint) || type == typeof(ulong) ||
                    type == typeof(short) || type == typeof(ushort) || type == typeof(byte) || type == typeof(sbyte) ||
                    type == typeof(double) || type == typeof(float) || type == typeof(decimal) ||
                    type == typeof(BigInteger)) return true;

                if (type.IsSZArray) return type != typeof(byte[]);
                if (!type.IsGenericType) return false;
                if (Nullable.GetUnderlyingType(type) is Type underlying) return IsSupported(underlying);
                var definition = type.GetGenericTypeDefinition();
                if (definition == typeof(List<>)) return true;
                return (definition == typeof(OrderedDictionary<,>) || definition == typeof(Dictionary<,>)) &&
                    type.GenericTypeArguments[0] == typeof(string);
            }
        }

        sealed class PythonJsonStringConverter : JsonConverter<string>
        {
            public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                throw new NotSupportedException();

            public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            {
                CheckUnicode(value);
                writer.WriteStringValue(value);
            }

            public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            {
                CheckUnicode(value);
                writer.WritePropertyName(value);
            }

            static void CheckUnicode(string value)
            {
                if (HasLoneSurrogate(value))
                    throw new JsonException("Python strings can contain unpaired surrogates.");
            }
        }

        sealed class PythonJsonNumberConverter<T>(Action<Utf8JsonWriter, T> write) : JsonConverter<T>
        {
            public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
                throw new NotSupportedException();

            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => write(writer, value);
        }
    }
}
