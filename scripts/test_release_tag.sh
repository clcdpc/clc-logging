#!/usr/bin/env bash
set -euo pipefail

check="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/check_release_tag.sh"
fixture="$(mktemp -d)"
trap 'cd / && rm -rf -- "$fixture"' EXIT
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
export RELEASE_TAG_CREATED=true
origin="$fixture/origin"
git init -q -b master "$origin"
git -C "$origin" config user.name 'Release fixture'
git -C "$origin" config user.email 'release@example.invalid'
git -C "$origin" commit -qm ancestor --allow-empty
ancestor="$(git -C "$origin" rev-parse HEAD)"
git -C "$origin" tag v1.0.0
git -C "$origin" commit -qm current --allow-empty
current="$(git -C "$origin" rev-parse HEAD)"
git -C "$origin" tag v1.1.0
git -C "$origin" tag -am prerelease v1.1.1-rc.1
annotated="$(git -C "$origin" rev-parse refs/tags/v1.1.1-rc.1)"
git -C "$origin" tag v01.1.0
git -C "$origin" tag v1.1.2 'HEAD^{tree}'

git -C "$origin" switch -qc feature
git -C "$origin" commit -qm unmerged --allow-empty
feature="$(git -C "$origin" rev-parse HEAD)"
git -C "$origin" tag v2.0.0
git -C "$origin" switch -q --orphan unrelated
git -C "$origin" commit -qm unrelated --allow-empty
unrelated="$(git -C "$origin" rev-parse HEAD)"
git -C "$origin" tag v3.0.0

git clone -q --no-local --no-tags "$origin" "$fixture/checkout"
cd "$fixture/checkout"
reject() {
  if bash "$check" "$@"; then
    echo "Incorrectly admitted $*." >&2
    exit 1
  fi
}

git checkout -q --detach "$current"
bash "$check" refs/tags/v1.1.0 "$current"
bash "$check" refs/tags/v1.1.1-rc.1 "$current"
bash "$check" refs/tags/v1.1.1-rc.1 "$annotated"
reject refs/heads/master "$current"
reject refs/tags/v01.1.0 "$current"
reject refs/tags/v1.1.2 "$current"  # A tree cannot be peeled to a commit.
reject refs/tags/v1.1.0 HEAD
reject refs/tags/v1.1.0 0000000000000000000000000000000000000000
git checkout -q --detach "$feature"
reject refs/tags/v2.0.0 "$feature"
git checkout -q --detach "$unrelated"
reject refs/tags/v3.0.0 "$unrelated"

git checkout -q --detach "$ancestor"
bash "$check" refs/tags/v1.0.0 "$ancestor"
reject refs/tags/v1.1.0 "$current"  # Checkout differs from push.
git -C "$origin" tag -f v1.0.0 "$current"
reject refs/tags/v1.0.0 "$ancestor"  # Original creation run rechecks before login.
git checkout -q --detach "$current"
RELEASE_TAG_CREATED=false reject refs/tags/v1.0.0 "$current"  # Update run matches the new target.
git -C "$origin" tag -d v1.0.0
git checkout -q --detach "$ancestor"
reject refs/tags/v1.0.0 "$ancestor"

git checkout -q --detach "$current"
bash "$check" refs/tags/v1.1.0 "$current"
git -C "$origin" branch -f master "$ancestor"
reject refs/tags/v1.1.0 "$current"  # Tag unchanged, master lost the commit before login.
git -C "$origin" branch -D master
reject refs/tags/v1.1.0 "$current"  # origin/master still exists locally.
git remote set-url origin "$fixture/missing"
reject refs/tags/v1.1.0 "$current"
echo "Release admission checks passed."
