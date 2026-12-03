# Copyright (c) 2026 The Typhon contributors.
# Licensed under the MIT License. See LICENSE file in the project root for full license information.


class _Value:
    def __get__(self, instance, owner=None):
        if instance is None:
            return owner.label + ":class"
        return owner.label + ":instance"


_Value = _Value()


class Imported:
    label = "import"
    value = _Value
    count = 5
