# Formal models

This folder holds TLA+ models of the BackWave protocols where a race costs the most and a test reaches the least. TLC checks every order of each model's steps within small bounds.

| Folder | Model | What it checks | Docs |
|---|---|---|---|
| `lease-fencing/` | `LeaseFencing.tla` | Lease fencing and the cancel request in the Postgres, SQL Server, and Oracle job stores, and the Transition Log ordinals they write | `.agents/skills/lease-fencing-model/SKILL.md` |
| `commit-horizon/` | `CommitHorizon.tla` | The Observer Commit Horizon and the writer epoch registration | `.agents/skills/commit-horizon-model/SKILL.md` |
| `agents-run-locks/` | `AgentRunLocks.tla` | The lock orders of the Agents run rows | `agents-run-locks/README.md` |
| `agents-budget/` | `AgentBudget.tla` | The Agents budget reservation protocol | `agents-budget/README.md` |

The docs of each model list its rules, its bounds, its mutants, and how to read a result. Read them before you change a model or trust a pass.

## Run a model

Run each command from the repository root.

```sh
tests/formal/lease-fencing/check.sh              # the adapter configs
tests/formal/lease-fencing/check.sh --mutants    # the planted breaks in mutants/
tests/formal/lease-fencing/check.sh --all        # both
tests/formal/lease-fencing/check.sh --config oracle.cfg

tests/formal/commit-horizon/check.sh             # every config
tests/formal/commit-horizon/check.sh --quick     # without the liveness runs
tests/formal/commit-horizon/check.sh --deep      # also Deep.cfg, at larger bounds
tests/formal/commit-horizon/check.sh --config Liveness.cfg

tests/formal/agents-run-locks/check.sh [--mutants | --all | --config <name>]
tests/formal/agents-budget/check.sh [--mutants | --all | --config <name>]
```

Each script prints one row per config: the expected result, the result, the distinct states, and the seconds. It exits 0 only when every config ends as its first line says, `\* expect: pass` or `\* expect: <Rule>`.

The two Agents scripts call `check-configs.sh`, which works for any spec whose configs follow that first-line rule:

```sh
tests/formal/check-configs.sh <Spec.tla> [--mutants | --all | --config <name>]
```

It turns off checkpoints and TLC's deadlock check. Each model states deadlock freedom as an invariant of its own. It deletes the TLC logs unless a config did not end as expected or `KEEP_TLC_LOGS=1` is set.

## TLC

`tlc.sh` runs TLC for every script here. To run it directly:

```sh
tests/formal/tlc.sh <Spec.tla> [extra TLC args]
```

- On the first run it downloads the pinned `tla2tools.jar` into `.cache/` and checks its hash. This needs network access.
- It uses Java 11 or later from `JAVA_HOME`, then a `java` on `PATH` that runs, then a JDK that mise installed. If none runs and mise is installed, it installs the pinned JDK with mise. When `JAVA_HOME` is set but has no working `bin/java`, it prints one warning line and goes on to the next choice.
- `TLC_WORKERS` sets the worker threads: a number, or `auto` for every core. The default is half the cores.
- `TLC_HEAP` sets the JVM heap, as for `-Xmx`. The default is `4g`.
- `TLC_LOG` sends all output to a file once the run has the lock.

## One TLC run at a time

`tlc.sh` runs one TLC process at a time on the machine, from any checkout. The lock is `/tmp/backwave-tlc.lock`, a symlink to the holder's PID and start time. A second run prints `Waiting for the TLC run of PID <pid> to finish` and starts when the first ends. A lock whose holder has exited is removed. The seconds that `lease-fencing/check.sh` and `commit-horizon/check.sh` print include this wait, so on a shared machine a short config can show a long time. `check-configs.sh` starts its clock when the run takes the lock.

Do not start TLC another way while a model runs. TLC keeps its state queue on disk, so check `df -h /` before a long run.
