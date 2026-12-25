#!/bin/zsh
set -e
cd "$(dirname "$0")"
export DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec
export PATH=/opt/homebrew/opt/dotnet@10/bin:$PATH
exec dotnet run -c Debug --globe --overview "$@"
