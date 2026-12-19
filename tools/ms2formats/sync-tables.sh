#!/usr/bin/env bash
# Copies MS2Godot's client table readers (src/Ms2.Formats/Tables) of one commit into third_party/Ms2.Formats.Tables and
# records the commit in its SOURCE file. Usage: tools/ms2formats/sync-tables.sh <MS2Godot checkout> <commit>
set -euo pipefail
src="$1"
commit="$(git -C "$src" rev-parse --verify "$2^{commit}")"
here="$(cd "$(dirname "$0")/../.." && pwd)"
dest="$here/third_party/Ms2.Formats.Tables"
files=$(git -C "$src" ls-tree --name-only "$commit" src/Ms2.Formats/Tables/ | grep '\.cs$' | xargs -n1 basename)
[ -n "$files" ] || { echo "no files under src/Ms2.Formats/Tables at $commit" >&2; exit 1; }
for f in "$dest"/*.cs; do
    [ -e "$f" ] || continue
    name="$(basename "$f")"
    echo "$files" | grep -qx "$name" || git -C "$here" rm -q "third_party/Ms2.Formats.Tables/$name"
done
for f in $files; do
    git -C "$src" show "$commit:src/Ms2.Formats/Tables/$f" > "$dest/$f"
done
{
    echo "repository: https://github.com/riyukuro/MS2Godot"
    echo "path: src/Ms2.Formats/Tables"
    echo "commit: $commit"
    echo "files: $(echo $files)"
} > "$dest/SOURCE"
echo "copied $(echo "$files" | wc -w) files at $commit"
