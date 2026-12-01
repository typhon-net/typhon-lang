# Copyright (c) 2026 The Typhon contributors.
# Licensed under the MIT License. See LICENSE file in the project root for full license information.

class PolicyBase:
    def clone(self, label: str = "default", **options):
        return label, list(options.items())


class Policy(PolicyBase):
    pass


default = Policy()
