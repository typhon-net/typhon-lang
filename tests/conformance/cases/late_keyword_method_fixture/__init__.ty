# Copyright (c) 2026 The Typhon contributors.
# Licensed under the MIT License. See LICENSE file in the project root for full license information.


class Command:
    def __init__(self, title: str, name: str, help: str, color: bool):
        self.title = title
        self.name = name
        self.help = help
        self.color = color

    def add_option(self, name: str, **options):
        converter = options["type"]
        return self.title, self.name, self.help, self.color, name, converter is int, converter(options["default"])


class Commands:
    def __init__(self, title: str):
        self.title = title

    def add_command(self, name: str, **options):
        return Command(self.title, name, options["help"], options["color"])


class Registry:
    def add_commands(self, **options):
        return Commands(options["title"])

    def typed_command(self, name: str, **options) -> Command:
        return Command("typed", name, options["help"], options["color"])
