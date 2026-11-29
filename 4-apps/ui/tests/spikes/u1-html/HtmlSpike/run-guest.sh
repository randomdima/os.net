#!/bin/sh
# Runs the U1 spike in the guest under KVM: the app on a copy of the data disk, through the shell
# (system-test.py --commands). Needs build/osnet-system.iso and build/osnet-disk.img (make system-test builds them).
# Output: .tmp/u1-spike/serial.log; the app's lines start with "htmlspike:".
set -e
cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
OUT=.tmp/u1-spike
SCALE=${SCALE:-4}
ITERATIONS=${ITERATIONS:-9}

dotnet build 4-apps/ui/tests/spikes/u1-html/HtmlSpike -c Release -v q --nologo

mkdir -p $OUT
# KEEP=1: reuse the disk and keep the guest's writes, so the host's JIT code cache from the previous run is warm (P8).
if [ -z "$KEEP" ] || [ ! -f $OUT/disk.img ]; then
    cp build/osnet-disk.img $OUT/disk.img
fi
H=build/bin/HtmlSpike/Release/net11.0
mcopy -o -i $OUT/disk.img $H/htmlspike.dll $H/htmlspike.deps.json $H/htmlspike.runtimeconfig.json $H/AngleSharp.dll \
    $H/AngleSharp.Css.dll $H/OsNet.Ui.dll $H/OsNet.Ui.Text.dll ::/apps/

python3 -I common/tests/system-test.py build/osnet-system.iso --smp=${SMP:-4} --timeout=${TIMEOUT:-900} --disk=$OUT/disk.img \
    --log=$OUT/serial.log ${KEEP:+--keep-disk-writes} --commands="run htmlspike $SCALE $ITERATIONS $MODE;gc"
grep -aE "^(htmlspike|gc):|exited with" $OUT/serial.log || true
