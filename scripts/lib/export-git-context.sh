#!/usr/bin/env bash
# Attach a local alternate object context and an index matching the export.
prepare_export_git_context() {
  local target="$1" sha="$2" git_dir="$3"
  mkdir -p "$target/.git/objects/info" "$target/.git/refs/heads" || return 1
  printf '[core]\n\trepositoryformatversion = 0\n\tbare = false\n' > "$target/.git/config" || return 1
  printf '%s\n' "$sha" > "$target/.git/HEAD" || return 1
  printf '%s/objects\n' "$git_dir" > "$target/.git/objects/info/alternates" || return 1
  git -C "$target" read-tree "$sha"
}
