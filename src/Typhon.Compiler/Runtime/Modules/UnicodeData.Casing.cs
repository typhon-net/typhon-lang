// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable
#pragma warning disable CS8981

namespace Typhon.Stdlib
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.IO.Compression;
    using System.Text;

    internal static partial class unicodedata
    {
        enum CasingContext : byte { Uncased, Cased, Ignorable }

        static readonly Lazy<CapitalizationTable> Capitalization = new(() => new CapitalizationTable(CasingData));

        sealed class CapitalizationTable
        {
            public readonly Dictionary<int, string> Title, Lower, FinalLower;
            readonly int[] _contextStarts;
            readonly CasingContext[] _contexts;

            public CapitalizationTable(string encoded)
            {
                using var buffer = new MemoryStream(Convert.FromBase64String(encoded), writable: false);
                using var stream = new GZipStream(buffer, CompressionMode.Decompress);
                using var reader = new BinaryReader(stream);
                Title = ReadMap(reader);
                Lower = ReadMap(reader);
                FinalLower = ReadMap(reader);
                _contextStarts = new int[reader.ReadInt32()];
                _contexts = new CasingContext[_contextStarts.Length];
                for (int i = 0; i < _contextStarts.Length; i++)
                {
                    _contextStarts[i] = reader.ReadInt32();
                    _contexts[i] = (CasingContext)reader.ReadByte();
                }
            }

            static Dictionary<int, string> ReadMap(BinaryReader reader)
            {
                int count = reader.ReadInt32();
                var map = new Dictionary<int, string>(count);
                for (int i = 0; i < count; i++)
                {
                    int codePoint = reader.ReadInt32();
                    map.Add(codePoint, Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32())));
                }
                return map;
            }

            public CasingContext Context(int codePoint)
            {
                int index = Array.BinarySearch(_contextStarts, codePoint);
                return _contexts[index >= 0 ? index : ~index - 1];
            }
        }

        internal static string CapitalizeUnicode(string text)
        {
            var data = Capitalization.Value;
            int first = CasingCodePoint(text, 0, out int offset);
            var result = new StringBuilder(text.Length);
            if (data.Title.TryGetValue(first, out var title)) result.Append(title);
            else result.Append(text, 0, offset);

            bool precedingCased = data.Context(first) == CasingContext.Cased;
            while (offset < text.Length)
            {
                int codePoint = CasingCodePoint(text, offset, out int width);
                if (precedingCased && data.FinalLower.TryGetValue(codePoint, out var final) &&
                    !HasFollowingCased(text, offset + width, data))
                    result.Append(final);
                else if (data.Lower.TryGetValue(codePoint, out var lower))
                    result.Append(lower);
                else
                    result.Append(text, offset, width);

                var context = data.Context(codePoint);
                if (context != CasingContext.Ignorable)
                    precedingCased = context == CasingContext.Cased;
                offset += width;
            }
            return result.ToString();
        }

        static bool HasFollowingCased(string text, int offset, CapitalizationTable data)
        {
            while (offset < text.Length)
            {
                int codePoint = CasingCodePoint(text, offset, out int width);
                var context = data.Context(codePoint);
                if (context != CasingContext.Ignorable) return context == CasingContext.Cased;
                offset += width;
            }
            return false;
        }

        static int CasingCodePoint(string text, int offset, out int width)
        {
            if (Rune.TryGetRuneAt(text, offset, out var rune))
            {
                width = rune.Utf16SequenceLength;
                return rune.Value;
            }
            // Rune has no value for an unpaired surrogate, so preserve the original code unit.
            width = 1;
            return text[offset];
        }
    }
}
