"""Record the #888 quickstart clock separately from prepared replay.

protects=full reading-to-login time, including retries and mistakes
fails_when=a prepared run, missing phase or second reader replaces the first-use record
no_claim=independent login verification, provider access or a performance threshold
"""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import platform
import sys
import time

from candidate_replay import require, source_identity, write
from replay_environment import SDK_VERSION

PHASES = ('read', 'configure', 'restore', 'pull', 'start', 'understood-login')


def mark(folder, event, *, context=None):
    """Append one immutable event. A mistake or retry remains part of the current phase."""
    now = datetime.now(timezone.utc)
    sample = time.monotonic_ns()
    if event == 'read':
        folder.mkdir(mode=0o700, parents=True, exist_ok=False)
        require(context is not None, 'missing first-use context')
    history = [json.loads(path.read_bytes()) for path in sorted(folder.glob('*.json'))]
    completed = [item['event'] for item in history if item['event'] in PHASES]
    require(completed == list(PHASES[:len(completed)]) and len(completed) < len(PHASES)
            and (event == PHASES[len(completed)] or (completed and event in ('mistake', 'retry'))),
            'first-use phase out of order')
    item = dict(event=event, utc=now.isoformat(), monotonicNs=sample, elapsedSeconds=0, wallSeconds=0)
    if history:
        require(history[-1]['monotonicNs'] <= sample and datetime.fromisoformat(history[-1]['utc']) <= now,
                'clock moved backwards')
        item['elapsedSeconds'] = (sample - history[0]['monotonicNs']) / 1_000_000_000
        item['wallSeconds'] = (now - datetime.fromisoformat(history[0]['utc'])).total_seconds()
    else:
        item['context'] = context
    write(folder / f'{len(history):06}.json', item)
    return item['elapsedSeconds']


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('event', choices=(*PHASES, 'mistake', 'retry'))
    parser.add_argument('--commit')
    parser.add_argument('--reader', choices=('human', 'agent'))
    parser.add_argument('--cache', choices=('cold', 'mixed', 'warm'))
    parser.add_argument('--network', choices=('offline', 'online', 'constrained'))
    parser.add_argument('--docker-version')
    parser.add_argument('--browser-version')
    parser.add_argument('--tooling-seconds', type=int)
    parser.add_argument('--provider-seconds', type=int)
    args = parser.parse_args()
    os.umask(0o077)
    try:
        context = None
        if args.event == 'read':
            import re

            require(args.reader and args.cache and args.network
                    and min(args.tooling_seconds, args.provider_seconds) >= 0
                    and all(re.fullmatch(r'[0-9]+(?:[.][0-9]+){0,3}', value)
                            for value in (args.docker_version, args.browser_version)), 'missing prerequisites')
            context = dict(reader=args.reader, cache=args.cache, network=args.network,
                           platform=[platform.system(), platform.release(), platform.machine()], sdkPin=SDK_VERSION,
                           docker=args.docker_version, browser=args.browser_version,
                           source=source_identity(args.commit),
                           separateToolingSeconds=args.tooling_seconds, separateProviderSeconds=args.provider_seconds)
        print(mark(args.output, args.event, context=context))
    except Exception as error:
        print(f'First-use event refused ({type(error).__name__}). Check clock, sequence and prerequisites.',
              file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
