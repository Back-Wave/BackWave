#!/usr/bin/env bash
# Model-checks AgentBudget.tla. Usage: check.sh [--mutants | --all | --config <name>]
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec "$here/../check-configs.sh" "$here/AgentBudget.tla" "$@"
