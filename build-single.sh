#!/bin/bash
set -e

ROOT="C:/Chat_by_claude"
CLIENT_PROJ="$ROOT/src/ChatApp.Client/ChatApp.Client.csproj"
LAUNCHER_PROJ="$ROOT/src/MyVibe.Launcher/MyVibe.Launcher.csproj"
PUBLISH_DIR="$ROOT/publish"
CLIENT_OUT="$PUBLISH_DIR/client-raw"
LAUNCHER_OUT="$PUBLISH_DIR/final"

echo "=== Step 1: Publish client ==="
rm -rf "$CLIENT_OUT"
dotnet publish "$CLIENT_PROJ" -c Release -o "$CLIENT_OUT" -p:DebugType=none -p:DebugSymbols=false --nologo -v q

echo "=== Step 2: Create zip ==="
rm -f "$ROOT/src/MyVibe.Launcher/app.zip"
cd "$CLIENT_OUT"
powershell -Command "Compress-Archive -Path './*' -DestinationPath '$ROOT/src/MyVibe.Launcher/app.zip' -Force"
cd "$ROOT"

echo "=== Step 3: Publish launcher ==="
rm -rf "$LAUNCHER_OUT"
dotnet publish "$LAUNCHER_PROJ" -c Release -o "$LAUNCHER_OUT" -p:DebugType=none -p:DebugSymbols=false --nologo -v q

echo "=== Done ==="
ls -lh "$LAUNCHER_OUT/MyVibe.exe"
echo "Output: $LAUNCHER_OUT/MyVibe.exe"
