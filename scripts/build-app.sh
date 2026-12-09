#!/bin/zsh
# Builds DriveShelf.app (and the dshelf command-line tool) into ./dist.
# Release builds are universal (Apple silicon + Intel). Works with the Command Line Tools;
# SwiftUI macros are taken from Xcode if present.
#   ./scripts/build-app.sh            release, universal
#   ./scripts/build-app.sh debug      debug, this Mac's architecture
#   ./scripts/build-app.sh release zip   also writes dist/DriveShelf-<version>-macOS.zip
set -euo pipefail
cd "${0:A:h}/.."
CONFIG=${1:-release}
PLUGINS=/Applications/Xcode.app/Contents/Developer/Platforms/MacOSX.platform/Developer/usr/lib/swift/host/plugins
EXTRA=()
[[ -d $PLUGINS ]] && EXTRA=(-Xswiftc -plugin-path -Xswiftc $PLUGINS)
[[ $CONFIG == release ]] && EXTRA+=(--arch arm64 --arch x86_64)
swift build -c $CONFIG --product DriveShelf $EXTRA
swift build -c $CONFIG --product dshelf $EXTRA
BIN=$(swift build -c $CONFIG $EXTRA --show-bin-path)
APP=dist/DriveShelf.app
rm -rf $APP dist/dshelf
mkdir -p $APP/Contents/MacOS $APP/Contents/Resources
cp $BIN/DriveShelf $APP/Contents/MacOS/DriveShelf
cp $BIN/dshelf dist/dshelf
cp Resources/Info.plist $APP/Contents/Info.plist
cp Resources/AppIcon.icns $APP/Contents/Resources/AppIcon.icns
codesign --force --sign - --timestamp=none $APP >/dev/null
codesign --force --sign - --timestamp=none dist/dshelf >/dev/null
echo "Built $APP and dist/dshelf"

if [[ ${2:-} == zip ]]; then
  VERSION=$(/usr/libexec/PlistBuddy -c "Print CFBundleShortVersionString" Resources/Info.plist)
  rm -f dist/DriveShelf-$VERSION-macOS.zip dist/dshelf-$VERSION-macOS.zip
  ditto -c -k --keepParent $APP dist/DriveShelf-$VERSION-macOS.zip
  ditto -c -k --norsrc --noextattr dist/dshelf dist/dshelf-$VERSION-macOS.zip
  (cd dist && shasum -a 256 *-$VERSION-macOS.zip > SHA256SUMS-$VERSION.txt)
  echo "Packed dist/DriveShelf-$VERSION-macOS.zip and dist/dshelf-$VERSION-macOS.zip"
fi
