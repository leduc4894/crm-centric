#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
. "$root/scripts/lib/scratch-cleanup.sh"
tmp=$(mktemp -d)
trap 'scratch_remove "$tmp"' EXIT
mkdir -p "$tmp/feed" "$tmp/consumer" "$tmp/nuget"
cp "$root/tests/ClientConsumers/dotnet-direct-list/Consumer.csproj" "$root/tests/ClientConsumers/dotnet-direct-list/Program.cs" "$tmp/consumer/"
dotnet pack "$root/sdks/dotnet/Crm.Client/Crm.Client.csproj" -c Release -o "$tmp/feed"
NUGET_PACKAGES="$tmp/nuget" dotnet restore "$tmp/consumer/Consumer.csproj" --source "$tmp/feed" --source https://api.nuget.org/v3/index.json
NUGET_PACKAGES="$tmp/nuget" dotnet run --project "$tmp/consumer/Consumer.csproj" -c Release --no-restore
