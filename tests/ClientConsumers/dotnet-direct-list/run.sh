#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
. "$root/scripts/lib/scratch-cleanup.sh"
tmp=$(mktemp -d)
trap 'scratch_remove "$tmp"' EXIT
mkdir -p "$tmp/feed" "$tmp/consumer" "$tmp/nuget" "$tmp/build"
# Build only source inputs in a clean tree so stale host obj/bin files cannot alter the package.
tar -C "$root" --exclude=bin --exclude=obj -cf - sdks/dotnet/Crm.Client Directory.Build.props Directory.Packages.props global.json | tar -C "$tmp/build" -xf -
cp "$root/tests/ClientConsumers/dotnet-direct-list/Consumer.csproj" "$root/tests/ClientConsumers/dotnet-direct-list/Program.cs" "$root/tests/ClientConsumers/dotnet-direct-list/packages.lock.json" "$tmp/consumer/"
image=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["dotnetImage"])' "$root/tools/contracts/toolchain.json")
docker run --rm -u "$(id -u):$(id -g)" -v "$tmp/build:/work" -v "$tmp:/scratch" -w /work -e HOME=/scratch -e DOTNET_CLI_HOME=/scratch -e NUGET_PACKAGES=/scratch/nuget "$image" sh -ec '
  dotnet restore sdks/dotnet/Crm.Client/Crm.Client.csproj --locked-mode
  dotnet pack sdks/dotnet/Crm.Client/Crm.Client.csproj -c Release --no-restore -p:IncludeSourceRevisionInInformationalVersion=false -p:PathMap=/work=/src -o /scratch/feed
'
python3 "$root/tests/ClientConsumers/normalize_packages.py" "$tmp/feed"
NUGET_PACKAGES="$tmp/nuget" dotnet restore "$tmp/consumer/Consumer.csproj" --locked-mode --source "$tmp/feed" --source https://api.nuget.org/v3/index.json
NUGET_PACKAGES="$tmp/nuget" dotnet run --project "$tmp/consumer/Consumer.csproj" -c Release --no-restore
