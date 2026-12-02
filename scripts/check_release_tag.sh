#!/usr/bin/env bash
set -euo pipefail

source "$(dirname "${BASH_SOURCE[0]}")/resolve_package_version.sh"
tag_ref="${1:?Expected the triggering tag ref}"
event_sha="${2:?Expected the triggering object SHA}"
if [[ "${RELEASE_TAG_CREATED:-}" != true ]]; then
  echo "Release admission requires a push that created the tag." >&2
  exit 1
fi
[[ "$tag_ref" == refs/tags/* && "$event_sha" =~ ^[0-9a-f]{40}$ ]] || {
  echo "Expected a full tag ref and a GitHub push SHA." >&2
  exit 1
}
resolve_package_version "$tag_ref" >/dev/null

# Fetch both named refs explicitly so a deleted tag or branch cannot pass from cache.
git fetch --atomic --no-tags origin \
  "+$tag_ref:refs/release-check/tag" \
  '+refs/heads/master:refs/remotes/origin/master'
release_commit="$(git rev-parse --verify "$event_sha^{commit}")"
tag_commit="$(git rev-parse --verify 'refs/release-check/tag^{commit}')"
master_commit="$(git rev-parse --verify 'refs/remotes/origin/master^{commit}')"
head_commit="$(git rev-parse --verify 'HEAD^{commit}')"
if [[ "$tag_commit" != "$release_commit" || "$head_commit" != "$release_commit" ]]; then
  echo "Tag $tag_ref ($tag_commit) and checkout ($head_commit) must match the push ($release_commit)." >&2
  exit 1
fi

if ! git merge-base --is-ancestor "$release_commit" "$master_commit"; then
  echo "Cannot verify $release_commit is reachable from origin/master ($master_commit)." >&2
  exit 1
fi
echo "Admitted $tag_ref at $release_commit against origin/master at $master_commit."
