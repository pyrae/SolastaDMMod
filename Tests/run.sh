#!/bin/bash
# Runs the DM Mod's test programs without starting the game. Only reads the game and mod files.
#   Tests/run.sh [DM Mod dll] [Finishing Business dll]      (defaults: the ones in the game folder's Mods)
# It tests exactly the dll it is given; it doesn't build the mod.
#
# Folders are settings: put them in Tests/local.sh (not in the repository) or in the environment.
#   GAME   a Solasta folder with Unity Mod Manager installed
#   STUBS  where the changed copies of Unity's files go. They are made from GAME when the folder is empty
#          (each call into the engine is emptied, so the code runs without the game) and must stay out of
#          any repository.
H="$(cd "$(dirname "$0")" && pwd)"; [ -f "$H/local.sh" ] && . "$H/local.sh"
[ -d "$GAME/Solasta_Data/Managed" ] || { echo "FAIL: set GAME to your Solasta folder (see the top of run.sh)"; exit 1; }
[ -n "$STUBS" ] || { echo "FAIL: set STUBS to a folder outside the repository (see the top of run.sh)"; exit 1; }
G=$(cygpath -m "$GAME"); M=$G/Solasta_Data/Managed; S=$(cygpath -m "$STUBS"); bad=0
DM=$(cygpath -m "${1:-$G/Mods/SolastaDMMod/SolastaDMMod.dll}"); FB=$(cygpath -m "${2:-$G/Mods/SolastaUnfinishedBusiness/SolastaUnfinishedBusiness.dll}")
for f in "$DM" "$FB"; do [ -f "$f" ] || { echo "FAIL: not found: $f"; exit 1; }; done
echo "DM Mod: $DM ($(sha256sum "$DM" | cut -c1-8))"; echo "Finishing Business: $FB ($(sha256sum "$FB" | cut -c1-8))"

build(){ (cd "$H/$1" && dotnet build -v quiet -p:SolastaInstallDir="$G" -p:CecilDir="$(dirname "$FB")" 2>&1 | grep -E " error " | sort -u); }
# Each program builds and runs on its own, all at the same time; the results are shown in order.
OUT=$(mktemp -d); trap 'rm -rf "$OUT"' EXIT; names=()
one(){ n=$1; shift; names+=("$n"); (rm -f "$H/$n/bin/Debug/net481/$n.exe"; build "$n"; "$H/$n/bin/Debug/net481/$n.exe" "$@" 2>&1) > "$OUT/$n" & }

if ! ls "$S"/UnityEngine*.dll >/dev/null 2>&1; then
  echo "== stubber"; mkdir -p "$S"; build stubber; "$H/stubber/bin/Debug/net481/stubber.exe" "$M" "$S" || exit 1
fi
one starttest "$M/UnityModManager" "$M" "$DM" "$S"
one resttest "$M" "$M/UnityModManager" "$DM" "$FB" "$S"
one lookuptest "$M" "$M/UnityModManager" "$DM" "$FB" "$S"
one guardtest "$M" "$M/UnityModManager" "$DM" "$FB" "$S"
wait
for n in "${names[@]}"; do echo "== $n"; grep -E "FAIL| error |ALL PASSED|Exception:" "$OUT/$n"; grep -q "ALL PASSED" "$OUT/$n" || bad=1; done
[ $bad = 0 ] && echo "RESULT: ALL PASSED" || echo "RESULT: FAILED"
exit $bad
