// Copyright (c) 2026 The Typhon contributors.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable

namespace Typhon.Stdlib
{
    using System;
    using Typhon.Runtime;

    internal static class _string
    {
        public static PyIterator<(string Literal, string? Field, string? Spec, string? Conversion)> formatter_parser(
            [PyPositionalOnly] object? format_string) =>
            new(Builtins.ParseFormatTemplate(RequireString(format_string, nameof(formatter_parser))).GetEnumerator());

        public static (object First, PyIterator<(bool Attribute, object Key)> Accessors) formatter_field_name_split(
            [PyPositionalOnly] object? field_name) =>
            Builtins.SplitFormatField(RequireString(field_name, nameof(formatter_field_name_split)));

        static string RequireString(object? value, string method) => value switch
        {
            string text => text,
            PyString text => text.Text,
            PyStrEnum member => member.value,
            _ => throw new InvalidCastException(
                $"{method}() argument must be str, not {Builtins.PyTypeName(Builtins.__type_of(value))}"),
        };
    }
}
