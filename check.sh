#!/usr/bin/env bash
# Every check of the repository, as CI runs them (.github/workflows/ci.yml): the pinned copy of the
# specification, the packages from the lockfiles, the format, the build (analyzers, warnings as
# errors), the tests on .NET 8, 9, 10 and 11 (one runtime after the other: they run local relays
# with real timeouts), and the package. Needs the SDK of global.json (11.0) and the .NET 8, 9, 10
# and 11 runtimes.
set -euo pipefail

cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

step() {
  printf '\n== %s\n' "$*"
}

step "The pinned copy of the specification"
dotnet run --project tools/Sattleme.Checkout.Spec -c Release -p:RestoreLockedMode=true -- check

step "Packages, from the lockfiles"
dotnet restore Sattleme.Checkout.sln --locked-mode

step "Format"
dotnet format Sattleme.Checkout.sln --verify-no-changes --no-restore

step "Build"
dotnet build Sattleme.Checkout.sln -c Release --no-restore

for framework in net8.0 net9.0 net10.0 net11.0; do
  step "Tests on $framework"
  dotnet test --project tests/Sattleme.Checkout.Tests -c Release -f "$framework" --no-build
done

step "Package"
rm -rf artifacts/package
dotnet pack src/Sattleme.Checkout -c Release --no-build -o artifacts/package
ls -l artifacts/package

printf '\nEvery check passed.\n'
