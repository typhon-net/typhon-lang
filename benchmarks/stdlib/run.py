# Copyright (c) 2026 The Typhon contributors.
# Licensed under the MIT License. See LICENSE file in the project root for full license information.

"""Measure fixed standard-library workloads against CPython and Typhon backends."""

import argparse
from ast import literal_eval
import hashlib
import json
import os
from pathlib import Path
import platform
import statistics
import subprocess
import sys
import sysconfig
import time


HERE = Path(__file__).resolve().parent
CASES = {
    "re": {"compile-patterns": 180, "search-logs": 4096, "findall-unicode": 320, "substitute": 512},
    "io": {"stringio-read-one": 128, "bytesio-readinto": 512, "text-decode": 256,
           "text-encode": 256, "buffered-file": 256},
    "json": {"loads-small": 4096, "dumps-small": 4096, "loads-large": 48,
             "dumps-large": 48, "stream-roundtrip": 24},
    "collections": {"deque-fifo": 32768, "deque-window": 8192, "counter-count": 64,
                    "counter-top": 1024, "defaultdict-group": 12288, "ordereddict-lru": 8192,
                    "namedtuple-record": 32768},
    "os": {"listdir": 96, "scandir-full": 64, "scandir-first": 256, "walk-tree": 32},
    "itertools": {"count-slice": 512, "chain-filter-batch": 128, "take-drop": 256,
                  "compress-pairwise": 128, "groupby-prefix": 96, "product-prefix": 48,
                  "tee-lockstep": 64, "tee-skew": 64},
    "functools": {"lru-hit": 32768, "lru-churn": 16384, "cache-keywords": 16384,
                  "partial-positional": 32768, "partial-keywords": 16384, "reduce": 512,
                  "dispatch": 8192, "cached-property": 32768, "cmp-sort": 256},
    "pathlib": {"join-inspect": 8192, "relative-rename": 8192, "iterdir": 96,
                "glob-flat": 96, "rglob-tree": 32, "read-bytes": 512, "write-read-text": 128},
    "struct": {"pack-endian": 8192, "unpack-endian": 8192, "native-padded": 8192,
               "pack-into": 16384, "unpack-from": 4096, "iter-unpack": 64},
    "copy": {"shallow-list": 4096, "shallow-dict": 4096, "shallow-set": 4096,
             "deep-tree": 128, "deep-graph": 2048, "copy-hooks": 4096},
    "gzip": {"read-binary": 64, "write-small": 256, "write-large": 64, "append": 128, "write-text": 128},
    "urllib.parse": {"split-unique": 2048, "split-edges": 2048, "quote-path": 4096,
                     "quote-safe": 8192, "unquote-utf8": 4096, "unquote-bytes": 4096,
                     "query-text": 256, "query-bytes": 256, "query-group": 256, "query-limit": 1024},
    "datetime": {"utc-offsets": 1024, "iso-fractions": 1024, "strptime": 1024, "fold-state": 1024,
                 "parse-errors": 128, "format": 1024, "arithmetic": 1024,
                 "to-ordinal": 256, "from-ordinal": 256, "weekday": 256, "iso-calendar": 256,
                 "from-iso-calendar": 256},
    "pickle": {"memory-protocols": 96, "file-transport": 24, "shared-cycle": 128, "in-band-buffer": 48},
    "binascii": {"encode-wrapped": 32, "encode-header": 2048, "decode-flat": 32},
    "zipfile": {"read-stored": 64, "read-deflated": 64, "append": 64, "member-names": 256},
    "base64": {"url-token": 8192, "url-buffer": 128, "url-unpadded": 128, "standard-buffer": 128,
               "altchars": 512, "strict-malformed": 1024, "base16": 128, "base32": 128,
               "base32hex": 128, "ascii85": 128, "base85": 128, "z85": 128},
    "csv": {"short": 512, "long": 512, "quoted": 512, "escaped": 512},
    "argparse": {"construct": 128, "options": 128, "subcommand": 128,
                 "known": 128, "help": 128, "error": 128},
    "codecs": {"utf8-decode": 64, "utf8-encode": 64, "utf8-lookup": 4096},
}
UPSTREAM_MODULES = {"io": "_pyio"}
SOURCE_DEPENDENCIES = {"pathlib": ("glob",)}
# Original _pyio uses wide seek cookies. Original urllib.parse uses Python ipaddress.
SOURCE_PREAMBLES = {"io": "# typhon: int=bigint\n", "urllib.parse": "#:pylib\n# typhon: int=bigint\n"}
PREPARE_MODULES = {"io", "os", "pathlib"}
TYPHON_CLOCK = """
from System import GC
from System.Diagnostics import Stopwatch
from System.Runtime.InteropServices import RuntimeInformation

print("runtime", RuntimeInformation.FrameworkDescription)
frequency = Stopwatch.Frequency
"""
PYTHON_CLOCK = """
from time import perf_counter_ns

print("runtime", "CPython")
frequency = 1000000000
"""


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def fingerprint_cli(path):
    files = [path, *(path.with_name(name) for name in ("typhon.dll", "Typhon.Compiler.dll", "Typhon.Runtime.dll"))]
    return {str(file): sha256(file) for file in files if file.is_file()}


def upstream_entry(library, module):
    path = library.joinpath(*module.split("."))
    return next((file for file in (path / "__init__.py", path.with_suffix(".py")) if file.is_file()), None)


def fingerprint_sources(library, modules):
    names = set(modules) | {UPSTREAM_MODULES.get(module, module) for module in modules}
    for module in modules:
        names.update(SOURCE_DEPENDENCIES.get(module, ()))
    files = set()
    for name in names:
        file = upstream_entry(library, name)
        if file is not None:
            files.update(file.parent.rglob("*.py") if file.name == "__init__.py" else [file])
    return {str(file.relative_to(library)): sha256(file) for file in sorted(files)}


def entry_source(module, cases, backend):
    source = (HERE / f"{module}.ty").read_text(encoding="utf-8")
    upstream = UPSTREAM_MODULES.get(module, module)
    if backend == "source":
        if upstream != module:
            source = source.replace(f"import {module}\n", f"import {upstream} as {module}\n", 1)
        selection = ",".join((upstream, *SOURCE_DEPENDENCIES.get(module, ())))
        source = SOURCE_PREAMBLES.get(module, "") + f"#:pylib-source {selection}\n" + source
    python = backend == "cpython"
    clock = PYTHON_CLOCK if python else TYPHON_CLOCK
    timestamp = "perf_counter_ns()" if python else "Stopwatch.GetTimestamp()"
    allocation = "-1" if python else "GC.GetAllocatedBytesForCurrentThread()"
    prepare = "    prepare()\n" if module in PREPARE_MODULES else ""
    verification = 'print("verify", case, verify(case))'
    if module == "argparse":
        # Usage and help contain newlines. Preserve them in the line-oriented output.
        verification = 'print("verify-repr", case, repr(str(verify(case))))'
    return source + "\nimport sys\n" + clock + f'''
print("provider", getattr({module}, "__file__", None))
if sys.argv[1] == "work":
{prepare}    warmups = int(sys.argv[2])
    samples = int(sys.argv[3])
    for case, repetitions in {list(cases.items())!r}:
        {verification}
        for warmup in range(warmups):
            print("check", case, workload(case, repetitions))
        for sample in range(samples):
            before_bytes = {allocation}
            start = {timestamp}
            checksum = workload(case, repetitions)
            elapsed = {timestamp} - start
            after_bytes = {allocation}
            allocated = -1 if before_bytes < 0 else after_bytes - before_bytes
            print("sample", case, elapsed, frequency, allocated, checksum)
'''


def invoke(command, arguments, directory, environment, log, timeout):
    start = time.perf_counter_ns()
    try:
        process = subprocess.run([*command, *arguments], cwd=directory, env=environment, capture_output=True,
                                 encoding="utf-8", timeout=timeout)
    except subprocess.TimeoutExpired:
        log.write_text(f"Timed out after {timeout} seconds.\n", encoding="utf-8")
        raise RuntimeError(f"Timed out after {timeout} seconds. See {log}.") from None
    seconds = (time.perf_counter_ns() - start) / 1e9
    log.write_text(process.stderr, encoding="utf-8")
    if process.returncode:
        raise RuntimeError(f"Process exited {process.returncode}. See {log}.")
    return process.stdout.splitlines(), seconds


def identity(lines):
    if len(lines) < 2 or not lines[0].startswith("runtime ") or not lines[1].startswith("provider "):
        raise RuntimeError("Benchmark did not report its runtime and module provider.")
    return {"runtime": lines[0][8:], "provider": lines[1][9:]}


def parse_samples(lines, cases, samples, warmups):
    checks = {case: [] for case in cases}
    measurements = {case: [] for case in cases}
    outputs = {}
    for line in lines[2:]:
        kind, case, value = line.split(" ", 2)
        if case not in cases:
            raise RuntimeError(f"Unknown benchmark case {case!r}.")
        if kind in ("verify", "verify-repr") and case not in outputs:
            if kind == "verify-repr":
                try:
                    value = literal_eval(value)
                except (SyntaxError, ValueError) as error:
                    raise RuntimeError(f"Invalid verification output for {case}.") from error
                if not isinstance(value, str):
                    raise RuntimeError(f"Invalid verification output for {case}.")
            outputs[case] = hashlib.sha256(value.encode("utf-8")).hexdigest()
        elif kind == "check":
            checks[case].append(int(value))
        elif kind == "sample":
            elapsed, frequency, allocated, checksum = map(int, value.split())
            if elapsed < 0 or frequency <= 0 or allocated < -1:
                raise RuntimeError(f"Invalid measurement for {case}.")
            checks[case].append(checksum)
            measurements[case].append({"milliseconds": elapsed * 1000 / frequency,
                                       "allocated_bytes": None if allocated == -1 else allocated})
        else:
            raise RuntimeError(f"Unexpected benchmark output for {case}.")
    fingerprints = {}
    for case in cases:
        if (len(measurements[case]) != samples or len(checks[case]) != samples + warmups or
                len(set(checks[case])) != 1 or case not in outputs):
            raise RuntimeError(f"Inconsistent results for {case}.")
        fingerprints[case] = {"output_sha256": outputs[case], "checksum": checks[case][0]}
    return fingerprints, measurements


def summarize(data):
    summary = {}
    for case, samples in data.items():
        times = [sample["milliseconds"] for sample in samples]
        allocations = [sample["allocated_bytes"] for sample in samples if sample["allocated_bytes"] is not None]
        summary[case] = {"median_ms": statistics.median(times), "min_ms": min(times), "max_ms": max(times),
                         "median_allocated_bytes": statistics.median(allocations) if allocations else None}
    return summary


def benchmark_module(module, variants, args, library, output):
    cases = CASES[module]
    source_path = upstream_entry(library, UPSTREAM_MODULES.get(module, module))
    results = {}
    commands = {}
    environments = {}
    directories = {}
    for backend, cli in variants.items():
        directory = output / module / backend
        directory.mkdir(parents=True)
        directories[backend] = directory
        is_python = backend == "cpython"
        fixture = directory / "benchmark.ty"
        fixture.write_text(entry_source(module, cases, backend), encoding="utf-8", newline="\n")
        environment = os.environ | {"TYPHON_CPYTHON": sys.executable, "TYPHON_PYLIB": str(library), "TYPHON_CACHE": "1",
                                    "TYPHON_CACHE_DIR": str(directory / "cache"), "TYPHON_SERVER": "0",
                                    "DOTNET_NOLOGO": "1", "PYTHONHASHSEED": "0"}
        if module == "argparse":
            environment.update(LC_ALL="C", LANGUAGE="C", COLUMNS="80")
        commands[backend] = ([sys.executable, "-I", "-X", "utf8", str(fixture)] if is_python else
                             [str(cli), "run", str(fixture), "--no-server"])
        environments[backend] = environment
        row = {"status": "pending", "entry_sha256": sha256(fixture), "cached_startup_seconds": [],
               "samples": {key: [] for key in cases}}
        results[backend] = row
        if backend == "source" and source_path is None:
            row.update(status="unavailable", error="The pinned CPython installation has no Python source for this module.")
            print(f"{module} source: {row['error']}", flush=True)
            continue
        try:
            lines, startup = invoke(commands[backend], ["startup"], directory, environment,
                                    directory / "cold-startup.log", args.timeout)
            detected = identity(lines)
            if backend == "source":
                if Path(detected["provider"]).resolve() != source_path.resolve():
                    raise RuntimeError(f"Unexpected source provider {detected['provider']!r}.")
            elif not is_python and detected["provider"] != "None":
                raise RuntimeError(f"Expected Typhon's managed provider, got {detected['provider']!r}.")
            row.update(detected, status="running", cold_startup_seconds=startup)
        except RuntimeError as error:
            row.update(status="unavailable" if backend == "source" else "failed", error=str(error))
            print(f"{module} {backend}: {row['status']}. {error}", flush=True)

    order = []
    oracle = None
    for index in range(args.processes):
        active = [backend for backend, row in results.items() if row["status"] == "running"]
        if not active or (index == 0 and results["cpython"]["status"] != "running"):
            break
        offset = index % len(active)
        for backend in active[offset:] + active[:offset]:
            command, directory, environment = commands[backend], directories[backend], environments[backend]
            row = results[backend]
            log = directory / f"{index}-work.log"
            order.append(backend)
            try:
                _, startup = invoke(command, ["startup"], directory, environment,
                                    directory / f"{index}-cached-startup.log", args.timeout)
                lines, _ = invoke(command, ["work", str(args.warmups), str(args.samples)],
                                  directory, environment, log, args.timeout)
                if identity(lines) != {key: row[key] for key in ("runtime", "provider")}:
                    raise RuntimeError("Runtime or module provider changed between launches.")
                checks, samples = parse_samples(lines, cases, args.samples, args.warmups)
                if backend == "cpython" and oracle is None:
                    oracle = checks
                if checks != oracle:
                    mismatches = [name for name in cases if oracle is None or checks[name] != oracle[name]]
                    (directory / f"{index}-mismatch.out").write_text("\n".join(lines) + "\n", encoding="utf-8")
                    raise RuntimeError(f"CPython output or checksum differs for {', '.join(mismatches)}.")
                row["cached_startup_seconds"].append(startup)
                for case, measurements in samples.items():
                    row["samples"][case].extend(measurements)
            except (ValueError, RuntimeError) as error:
                row.update(status="failed", error=str(error))
                print(f"{module} {backend}: {error}", flush=True)
        if results["cpython"]["status"] != "running":
            break

    for backend, row in results.items():
        if row["status"] != "running":
            continue
        if len(row["cached_startup_seconds"]) != args.processes:
            row["status"] = "failed"
            continue
        row.update(status="verified", summary=summarize(row["samples"]),
                   median_cached_startup_seconds=statistics.median(row["cached_startup_seconds"]))
        print(f"{module} {backend}: " + ", ".join(f"{case} {item['median_ms']:.2f} ms"
                                                    for case, item in row["summary"].items()), flush=True)
    return {"calls_per_sample": cases, "process_order": order, "oracle": oracle, "backends": results}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--typhon", type=Path, required=True, help="Path to the baseline Typhon CLI")
    parser.add_argument("--candidate", type=Path, help="Optional Typhon CLI to compare on the same inputs")
    parser.add_argument("--out", type=Path, required=True, help="New directory for measurements and diagnostics")
    parser.add_argument("--processes", type=int, default=3)
    parser.add_argument("--warmups", type=int, default=3)
    parser.add_argument("--samples", type=int, default=5)
    parser.add_argument("--timeout", type=int, default=180, help="Seconds allowed per process")
    parser.add_argument("--skip-source", action="store_true")
    parser.add_argument("modules", nargs="*", metavar="MODULE", help=f"Default modules: {', '.join(CASES)}")
    args = parser.parse_args()
    if min(args.processes, args.samples, args.timeout) < 1 or args.warmups < 0:
        parser.error("Process, sample and timeout counts must be positive. Warmups must be non-negative.")
    modules = list(dict.fromkeys(args.modules)) or list(CASES)
    if any(module not in CASES for module in modules):
        parser.error(f"Available modules: {', '.join(CASES)}")
    library = Path(sysconfig.get_path("stdlib")).resolve(strict=True)
    variants = {"cpython": None, "managed": args.typhon.resolve(strict=True)}
    if not args.skip_source:
        variants["source"] = variants["managed"]
    if args.candidate:
        variants["candidate"] = args.candidate.resolve(strict=True)
    output = args.out.resolve()
    output.mkdir(parents=True)
    binaries = {backend: fingerprint_cli(cli) for backend, cli in variants.items() if cli is not None}
    suite = {path.name: sha256(path) for path in (Path(__file__).resolve(), *(HERE / f"{name}.ty" for name in modules))}
    source = fingerprint_sources(library, modules)
    result = {"python": sys.version.split()[0], "platform": platform.platform(),
              "logical_cpus": os.cpu_count(), "dotnet_processor_count": os.environ.get("DOTNET_PROCESSOR_COUNT"),
              "processes": args.processes,
              "warmups_per_process": args.warmups, "timed_samples_per_process": args.samples,
              "suite_sha256": suite, "upstream_source_sha256": source, "typhon_binaries": binaries, "modules": {}}
    for module in modules:
        result["modules"][module] = benchmark_module(module, variants, args, library, output)
        (output / "results.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    if (suite != {file: sha256(HERE / file) for file in suite} or
            source != fingerprint_sources(library, modules) or
            any(fingerprint_cli(variants[backend]) != fingerprints for backend, fingerprints in binaries.items())):
        raise RuntimeError("A benchmark fixture, upstream source file, or compiler binary changed during the run.")
    result["inputs_verified"] = True
    (output / "results.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(output / "results.json")
    return int(any(row["status"] != "verified" for module in result["modules"].values()
                   for backend, row in module["backends"].items() if backend != "source"))


if __name__ == "__main__":
    sys.exit(main())
