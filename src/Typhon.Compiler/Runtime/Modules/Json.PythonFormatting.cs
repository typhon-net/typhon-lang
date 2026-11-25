// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Runtime.CompilerServices;
    using System.Text;

    internal static partial class json
    {
        static readonly SearchValues<char> JsonFormattingTokens = SearchValues.Create("\"[]{}:,");
        static readonly SearchValues<char> JsonPlainAscii = SearchValues.Create(
            " !#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_`abcdefghijklmnopqrstuvwxyz{|}~");

        // Apply Python's presentation rules to the compact tokens already emitted by Utf8JsonWriter.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        static string FormatPythonJson(ReadOnlySpan<byte> compact, bool ensureAscii, string? indent,
                                       string itemSeparator, string keySeparator, Dictionary<int, string>? surrogateStrings,
                                       StringBuilder output)
        {
            string text = Encoding.UTF8.GetString(compact);
            if (indent == null && itemSeparator == "," && keySeparator == ":" && surrogateStrings == null &&
                (!ensureAscii || compact.IndexOfAnyInRange((byte)0x7f, byte.MaxValue) < 0) && !HasJsonEscapeToNormalize(compact))
                return text;

            output.EnsureCapacity(text.Length);
            int depth = 0, stringOrdinal = 0;
            for (int position = 0; position < text.Length;)
            {
                var remaining = text.AsSpan(position);
                int next = remaining.IndexOfAny(JsonFormattingTokens);
                if (next < 0) { output.Append(remaining); break; }
                output.Append(remaining[..next]);
                position += next;
                char token = text[position++];
                switch (token)
                {
                    case '"':
                        string? original = null;
                        surrogateStrings?.TryGetValue(stringOrdinal++, out original);
                        position += FormatPythonJsonString(output, text.AsSpan(position), ensureAscii, original);
                        break;
                    case '[':
                    case '{':
                        output.Append(token);
                        depth++;
                        if (text[position] != (token == '[' ? ']' : '}')) AppendLine();
                        break;
                    case ']':
                    case '}':
                        depth--;
                        if (text[position - 2] != (token == ']' ? '[' : '{')) AppendLine();
                        output.Append(token);
                        break;
                    case ',': output.Append(itemSeparator); AppendLine(); break;
                    case ':': output.Append(keySeparator); break;
                }
            }
            return output.ToString();

            void AppendLine()
            {
                if (indent == null) return;
                output.Append('\n');
                if (indent.Length != 0)
                    for (int i = 0; i < depth; i++) output.Append(indent);
            }
        }

        static bool HasJsonEscapeToNormalize(ReadOnlySpan<byte> compact)
        {
            int escape = compact.IndexOf((byte)'\\');
            while (escape >= 0)
            {
                // The writer's short quote, backslash, and control escapes already match Python.
                if (compact[escape + 1] is (byte)'u' or (byte)'/') return true;
                compact = compact[(escape + 2)..];
                escape = compact.IndexOf((byte)'\\');
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        static int FormatPythonJsonString(StringBuilder output, ReadOnlySpan<char> encoded, bool ensureAscii, string? original)
        {
            output.Append('"');
            if (original != null) AppendJsonStringCharacters(output, original, ensureAscii);
            int position = 0;
            while (true)
            {
                var remaining = encoded[position..];
                int next = remaining.IndexOfAny('"', '\\');
                if (original == null)
                {
                    if (ensureAscii) AppendJsonStringCharacters(output, remaining[..next], true);
                    else output.Append(remaining[..next]);
                }
                position += next;
                if (encoded[position++] == '"') break;
                char escape = encoded[position++];
                if (escape == 'u')
                {
                    if (original == null)
                    {
                        var codeUnit = (char)ushort.Parse(encoded.Slice(position, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                        AppendJsonStringCharacter(output, codeUnit, ensureAscii);
                    }
                    position += 4;
                }
                else if (original == null)
                {
                    if (escape != '/') output.Append('\\');
                    output.Append(escape);
                }
            }
            output.Append('"');
            return position;
        }

        static void AppendJsonStringCharacters(StringBuilder output, ReadOnlySpan<char> text, bool ensureAscii)
        {
            int next = ensureAscii ? text.IndexOfAnyExcept(JsonPlainAscii) : text.IndexOfAny(StringStops);
            while (next >= 0)
            {
                output.Append(text[..next]);
                AppendJsonStringCharacter(output, text[next], ensureAscii);
                text = text[(next + 1)..];
                next = ensureAscii ? text.IndexOfAnyExcept(JsonPlainAscii) : text.IndexOfAny(StringStops);
            }
            output.Append(text);
        }

        static void AppendJsonStringCharacter(StringBuilder output, char c, bool ensureAscii)
        {
            switch (c)
            {
                case '"': output.Append("\\\""); return;
                case '\\': output.Append("\\\\"); return;
                case '\b': output.Append("\\b"); return;
                case '\f': output.Append("\\f"); return;
                case '\n': output.Append("\\n"); return;
                case '\r': output.Append("\\r"); return;
                case '\t': output.Append("\\t"); return;
            }
            if (c >= ' ' && (!ensureAscii || c < '\u007f'))
            {
                output.Append(c);
                return;
            }
            const string hex = "0123456789abcdef";
            Span<char> escape = stackalloc char[] { '\\', 'u', hex[c >> 12], hex[(c >> 8) & 15], hex[(c >> 4) & 15], hex[c & 15] };
            output.Append(escape);
        }
    }
}
