#!/bin/zsh
# Runs the tests. With only the Command Line Tools, Swift Testing and SwiftUI macros need explicit plugin paths.
set -euo pipefail
cd "${0:A:h}/.."
EXTRA=()
for p in /Library/Developer/CommandLineTools/usr/lib/swift/host/plugins/testing \
         /Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/usr/lib/swift/host/plugins; do
  [[ -d $p ]] && EXTRA+=(-Xswiftc -plugin-path -Xswiftc $p)
done
swift test $EXTRA "$@"
