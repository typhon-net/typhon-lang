# Copyright (c) 2026 The Typhon contributors.
# Licensed under the MIT License. See LICENSE file in the project root for full license information.

LABEL = "captured"
captures: list[int] = []


def make_items() -> list[int]:
    captures.append(1)
    return [4]


class ArchiveBase:
    pass


class Archive(ArchiveBase):
    def __init__(self, label: str = LABEL, items: list[int] = make_items()) -> None:
        self.label = label
        self.items = items


LABEL = "rebound"
