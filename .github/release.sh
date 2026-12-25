#!/usr/bin/env bash
# Creates a release for the version in AssemblyInfo.cs, unless that version already has one.
set -euo pipefail
version=$(sed -nE 's/.*AssemblyFileVersion\("([0-9]+\.[0-9]+\.[0-9]+).*/\1/p' src/AssemblyInfo.cs)
if [ -z "$version" ]; then
  echo "No version found in src/AssemblyInfo.cs"
  exit 1
fi
if gh release view "v$version" > /dev/null 2>&1; then
  echo "v$version is already released."
  exit 0
fi
gh release create "v$version" output/BatToExe.exe output/bat2exe.exe \
  --title "BAT to EXE $version" --notes-file .github/release-notes.md --target "$GITHUB_SHA"
