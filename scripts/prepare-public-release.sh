#!/usr/bin/env bash
set -euo pipefail

# Creates (or updates) a parentless single-commit branch `public-release` from the current HEAD tree
# WITHOUT modifying `main` or the working directory.
# This ensures zero historical commits (and zero internal IPs/hostnames/paths from early development)
# are included when pushing to a public GitHub repository.
#
# Optional environment overrides:
#   GIT_PUBLIC_NAME="Your Name"
#   GIT_PUBLIC_EMAIL="123456+username@users.noreply.github.com"

BRANCH_NAME="${1:-public-release}"
COMMIT_MSG="${2:-Initial public release of zdmcpterm v1.0.0}"

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

if ! git diff --quiet || ! git diff --cached --quiet; then
  echo "Error: Working tree has uncommitted changes. Commit your changes on 'main' first." >&2
  exit 1
fi

TREE_SHA="$(git rev-parse HEAD^{tree})"

AUTHOR_NAME="${GIT_PUBLIC_NAME:-$(git config user.name)}"
AUTHOR_EMAIL="${GIT_PUBLIC_EMAIL:-$(git config user.email)}"

COMMIT_SHA="$(
  GIT_AUTHOR_NAME="$AUTHOR_NAME" \
  GIT_AUTHOR_EMAIL="$AUTHOR_EMAIL" \
  GIT_COMMITTER_NAME="$AUTHOR_NAME" \
  GIT_COMMITTER_EMAIL="$AUTHOR_EMAIL" \
  git commit-tree "$TREE_SHA" -m "$COMMIT_MSG"
)"

git update-ref "refs/heads/$BRANCH_NAME" "$COMMIT_SHA"

echo "==> Created clean single-commit branch '$BRANCH_NAME' at $COMMIT_SHA"
echo "    Author: $AUTHOR_NAME <$AUTHOR_EMAIL>"
echo "    History commit count on '$BRANCH_NAME': $(git rev-list --count "$BRANCH_NAME")"
echo ""
echo "Push to a new public GitHub repository with:"
echo "  git remote add github git@github.com:sayzard/zdmcpterm.git"
echo "  git push -u github $BRANCH_NAME:main"
