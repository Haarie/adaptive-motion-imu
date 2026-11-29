#!/bin/bash
# Simulated motion auto-tune against a fake SimHub Motion API (no SimHub, no rig). Usage: bash tools/simtune/run.sh
set -e
cd "$(dirname "$0")"; D=../../SimSpares.AdaptiveMotion; T=$(mktemp -d)
python3 fake_simhub.py $D/Tests/profile_details.json 18899 $T/calls.log & SRV=$!; trap "kill $SRV" EXIT; sleep 1
mcs -langversion:latest -out:$T/sim.exe SimTune.cs $D/IO/SimHubMotionApi.cs $D/Core/ProfileDetailsParser.cs $D/Core/TuneSession.cs $D/Core/TuneTargets.cs $D/Core/EffectFit.cs $D/Core/MiniJson.cs
mono $T/sim.exe 18899
echo "== API calls: $(wc -l < $T/calls.log) ($(grep -c SetEffectMotionStrength $T/calls.log) strength, $(grep -c SetEffectIsolated $T/calls.log) isolate, $(grep -c DisableAll $T/calls.log) disable-all)"
