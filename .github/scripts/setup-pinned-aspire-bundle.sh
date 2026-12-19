#!/usr/bin/env bash
set -euo pipefail

exec dnx --yes aspire.cli@13.6.5 -- setup --install-path "$HOME/.aspire" --non-interactive
