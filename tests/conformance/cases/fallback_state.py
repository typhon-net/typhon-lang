# Copyright (c) 2026 The Typhon contributors.
# Licensed under the MIT License. See LICENSE file in the project root for full license information.

class StreamHandler(object):
    def label(self):
        return "stream"


class _StderrHandler(StreamHandler):
    def label(self):
        return "stderr"


class _OtherHandler(StreamHandler):
    def label(self):
        return "other"


last_resort = _StderrHandler()
sibling_target = _StderrHandler()
stable = StreamHandler()
count: int = 3


def read_last_resort():
    return last_resort.label()
