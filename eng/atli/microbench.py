#!/usr/bin/env python3
"""Micro benchmark of the Atli compiler on captured Csc command lines.

  mb.py capture <name> <project.csproj> [msbuild args...]
      Builds the one project through the dev-box wrapper (references not rebuilt) and keeps the
      exact command line the compile cache's lookup recorded, as <name>.args.
  mb.py run <rounds> <label>=<name>[:reuse[:<baseline label>]] ...
      Runs each variant <rounds> times, interleaved, in the fixed-path sandbox on four cores,
      with outputs redirected to scratch. ':reuse' turns analysis reuse on with the record a
      first unmeasured run of that variant wrote as its only baseline (or the record of another
      variant when a baseline label is given). Prints median and best wall and CPU seconds, each variant's best CPU against the first variant's, and the
      same ratio taken round by round.

Environment: MB_WORKTREE (the Atli checkout), MB_TOOLSET (compiler toolset directory),
MB_ROOT (the path the command lines name; default ATLI_BUILD_ROOT, and no sandbox when it is
the checkout itself, as on a CI runner), MB_CORES (default 0-3), MB_OPTIONS_<LABEL> (extra reuse option lines, ';'-separated),
MB_SWAP_<LABEL> ('old=>new' argument text replacements, ';'-separated).
"""
import os, re, shutil, statistics, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
WORKTREE = os.environ.get('MB_WORKTREE') or sys.exit('set MB_WORKTREE to an Atli checkout that has been built')
ROOT = os.environ.get('MB_ROOT') or os.environ.get('ATLI_BUILD_ROOT', '/home/runner/_work/atli/atli')
TOOLSET = os.environ.get('MB_TOOLSET') or sys.exit('set MB_TOOLSET to a compiler toolset directory')
CORES = os.environ.get('MB_CORES', '0-3')
NUGET = os.environ.get('NUGET_PACKAGES', os.path.expanduser('~/.nuget/packages'))
SANDBOX_NUGET = os.environ.get('ATLI_SANDBOX_NUGET_PACKAGES', '')
OUT = os.path.join(os.environ.get('MB_HOME', os.getcwd()), 'artifacts', 'out')  # '/artifacts/' keeps nothing here a project reference by accident
REDIRECTED = ('/out:', '/refout:', '/doc:', '/pdb:', '/generatedfilesout:', '/errorlog:')


def sandbox(cwd, command, stdout=None, stderr=None):
    if os.path.realpath(WORKTREE) == os.path.realpath(ROOT):  # a CI runner: the checkout is already at the fixed path
        return subprocess.run(command, cwd=cwd, stdout=stdout, stderr=stderr)
    binds = ['--dev-bind', '/', '/', '--bind', WORKTREE, ROOT]
    if SANDBOX_NUGET:
        binds += ['--bind', NUGET, SANDBOX_NUGET]
    return subprocess.run(['bwrap', *binds, '--chdir', cwd, '--die-with-parent', '--', *command], stdout=stdout, stderr=stderr)


def capture(name, project, extra):
    env = dict(os.environ, ATLI_ALLOW_CI_TIER='1')
    build = subprocess.run(['./tooling/scripts/dotnet-build.sh', 'build', project, '-c', 'Release', '--no-restore', '-v:q',
                            '-p:BuildProjectReferences=false', *extra], cwd=WORKTREE, env=env, capture_output=True, text=True)
    if build.returncode != 0:
        sys.exit(f'capture build failed:\n{build.stdout[-2000:]}{build.stderr[-2000:]}')
    assembly = os.path.splitext(os.path.basename(project))[0]
    request = os.path.join(WORKTREE, 'artifacts', 'obj', assembly, 'release', 'atli-compile-cache', 'request.txt')
    lines = open(request).read().split('\n')
    fields = dict(line.split('=', 1) for line in lines[:lines.index('--')] if '=' in line)
    args = [line for line in lines[lines.index('--') + 1:] if line]
    with open(os.path.join(os.environ.get('MB_HOME', os.getcwd()), name + '.args'), 'w') as f:
        f.write(fields['projectDirectory'] + '\n' + '\n'.join(args) + '\n')
    analyzers = sum(1 for a in args if a.startswith('/analyzer:'))
    print(f'{name}: {len(args)} arguments, {analyzers} analyzers, compiler {fields["compilerDirectory"]}')


def response(name, label, swaps):
    lines = open(os.path.join(os.environ.get('MB_HOME', os.getcwd()), name + '.args')).read().split('\n')
    directory, args = lines[0], [line for line in lines[1:] if line]
    # A generated file's path hangs off the output directory and is part of its identity, and a real
    # build has one output directory, so every variant of one command line compiles into the same one.
    out = os.path.join(OUT, name)
    os.makedirs(out, exist_ok=True)
    rewritten, assembly = [], None
    for arg in args:
        for old, new in swaps:
            arg = arg.replace(old, new)
        for prefix in REDIRECTED:
            if arg.startswith(prefix):
                path = arg[len(prefix):].strip('"')
                arg = prefix + os.path.join(out, os.path.basename(path))
                if prefix == '/out:':
                    assembly = os.path.join(out, os.path.basename(path))
        rewritten.append(arg)
    rsp = os.path.join(out, label + '.rsp')
    open(rsp, 'w').write('\n'.join(rewritten) + '\n')
    return directory, rsp, assembly


def prepare(v, record):
    """Sets the shared output directory up for one compile of this variant."""
    shutil.rmtree(v['reuse_dir'], ignore_errors=True)
    if not v['reuse']:
        return
    os.makedirs(v['reuse_dir'])
    extra = os.environ.get('MB_OPTIONS_' + v['label'].upper().replace('-', '_'), '').replace(';', '\n')
    open(os.path.join(v['reuse_dir'], 'options'), 'w').write(f'log={v["log"]}\nnames={os.path.join(OUT, "names")}\n{extra}\n')
    if record is not None:  # the only earlier record is the baseline: never a previous run's own
        open(os.path.join(v['reuse_dir'], 'baseline-main'), 'wb').write(record)


def compile_once(directory, rsp):
    start = time.perf_counter()
    before = os.times()
    result = sandbox(directory, ['taskset', '-c', CORES, os.path.join(TOOLSET, 'bincore', 'csc'), '@' + rsp],
                     stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    after = os.times()
    wall = time.perf_counter() - start
    if result.returncode != 0:
        sys.exit('compile failed:\n' + result.stdout.decode(errors='replace')[-3000:])
    return wall, (after.children_user - before.children_user) + (after.children_system - before.children_system)


def run(rounds, specs):
    variants = []
    for spec in specs:
        label, rest = spec.split('=', 1)
        parts = rest.split(':')
        swaps = []
        for swap in os.environ.get('MB_SWAP_' + label.upper().replace('-', '_'), '').split(';'):
            if '=>' in swap:
                swaps.append(tuple(swap.split('=>', 1)))
        variants.append({'label': label, 'name': parts[0], 'reuse': len(parts) > 1 and parts[1] == 'reuse',
                         'baseline': parts[2] if len(parts) > 2 else None, 'swaps': swaps, 'wall': [], 'cpu': []})
    for v in variants:
        v['directory'], v['rsp'], v['assembly'] = response(v['name'], v['label'], v['swaps'])
        v['reuse_dir'] = v['assembly'] + '.atli-reuse'
        v['log'] = os.path.join(OUT, v['name'], v['label'] + '.reuse.log')
        if os.path.exists(v['log']):
            os.remove(v['log'])
    records = {}
    for v in variants:  # an unmeasured first run: warms the file cache, and writes the record for reuse variants
        prepare(v, None)
        compile_once(v['directory'], v['rsp'])
        if v['reuse']:
            records[v['label']] = open(os.path.join(v['reuse_dir'], 'state'), 'rb').read()
    for v in variants:
        if v['reuse']:
            v['record'] = records[v['baseline'] or v['label']]
    for round_index in range(rounds):
        order = variants if round_index % 2 == 0 else list(reversed(variants))
        for v in order:
            prepare(v, v.get('record'))
            wall, cpu = compile_once(v['directory'], v['rsp'])
            v['wall'].append(wall)
            v['cpu'].append(cpu)
    base = variants[0]
    print(f'{"variant":34} {"wall med":>9} {"wall min":>9} {"cpu med":>9} {"cpu min":>9} {"best vs 1st":>13} {"reused":>12}')
    for v in variants:
        reused = ''
        if v['reuse']:
            log = open(v['log']).read().strip().split('\n')
            last = [line for line in log if '\ttier=' in line][-1]
            reused = re.search(r'reused=(\d+)', last).group(1) + '/' + re.search(r'trees=(\d+)', last).group(1)
        # The best run is the estimate: other builds on the box only ever add time.
        ratio = min(v['cpu']) / min(base['cpu']) - 1
        print(f'{v["label"]:34} {statistics.median(v["wall"]):9.2f} {min(v["wall"]):9.2f} {statistics.median(v["cpu"]):9.2f} {min(v["cpu"]):9.2f} {ratio:+12.1%} {reused:>12}')
    print('cpu spread (max/min) per variant: ' + ', '.join(f'{v["label"]} {max(v["cpu"]) / min(v["cpu"]):.2f}' for v in variants))
    # Each round compiles every variant once, so a round's ratio to the first variant cancels what the
    # machine was doing during that round. The median of those ratios is the estimate on a noisy runner.
    paired = {v['label']: sorted(c / b - 1 for c, b in zip(v['cpu'], base['cpu'])) for v in variants[1:]}
    print('cpu vs 1st, per round (median [low, high]): ' + ', '.join(
        f'{label} {statistics.median(r):+.1%} [{r[0]:+.1%}, {r[-1]:+.1%}]' for label, r in paired.items()))
    for v in variants:
        print('cpu rounds\t' + v['label'] + '\t' + '\t'.join(f'{c:.2f}' for c in v['cpu']))


if __name__ == '__main__':
    if len(sys.argv) >= 4 and sys.argv[1] == 'capture':
        capture(sys.argv[2], sys.argv[3], sys.argv[4:])
    elif len(sys.argv) >= 4 and sys.argv[1] == 'run':
        run(int(sys.argv[2]), sys.argv[3:])
    else:
        sys.exit(__doc__)
