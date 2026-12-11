"""Summarize a single build's opt-in csc and VBCSCompiler profile directory."""

import argparse
import collections
from pathlib import Path
from statistics import median


def read(path):
    return dict(field.split("=", 1) for field in path.read_text().split())


def summarize(directory):
    clients = {path.stem: read(path) for path in directory.glob("*.client")}
    servers = {path.stem: read(path) for path in directory.glob("*.server")}
    unpaired = [read(path) for path in directory.glob("*.unpaired")]
    if not clients and not unpaired:
        raise SystemExit("No shared requests recorded. Check the profile path and compiler version.")

    if unpaired:
        print(f"serverOnly={len(unpaired)} (non-csc clients, see MSBuild logs for fallback counts)")
    completed = {key for key, row in clients.items() if row["outcome"] == "server"}
    paired = completed & servers.keys()
    print(f"sharedCsc={len(clients)} served={len(completed)} fallbacks={len(clients) - len(completed)} "
          f"missingServer={len(completed - paired)} missingClient={len(servers.keys() - clients.keys())}")
    if paired:
        startup = [int(clients[key]["startupUs"]) for key in paired]
        outside = [int(clients[key]["requestUs"]) - int(servers[key]["runUs"]) for key in paired]
        cpu = sum(int(clients[key]["cpuUs"]) for key in paired)
        print(f"paired={len(paired)} medianStartupMs={median(startup) / 1000:.2f} "
              f"medianOutsideRunMs={median(outside) / 1000:.2f} totalClientCpuMs={cpu / 1000:.2f}")

    # Requests can overlap and finish out of order. Each server's counters are cumulative.
    totals = collections.defaultdict(collections.Counter)
    for row in [*servers.values(), *unpaired]:
        values = {key: int(value) for key, value in row.items() if key not in ("pid", "runUs")}
        totals[row["pid"]] |= collections.Counter(values)
    for pid, counters in sorted(totals.items()):
        print(f"serverPid={pid}", *(f"{key}={counters[key]}" for key in (
            "capacity", "hits", "insertions", "evictions", "duplicates", "loadUs", "cpuUs", "peakBytes")))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    summarize(parser.parse_args().directory)
