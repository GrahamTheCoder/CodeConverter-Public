#!/bin/bash
# run.sh FILE.txt TAG... : split FILE on lines "'''' name", convert VB->C#, compile+run both, compare
R=$(cd "$(dirname "$0")" && pwd); f=$1; shift; n=$(basename $f .txt); rm -rf $R/p/$n; mkdir -p $R/p/$n
awk -v d=$R/p/$n '/^'"''''"' /{f=d"/"$2".vb";next}{print > f}' $f
for t in $@; do TAG=$t dotnet $R/h/$t/bin/Debug/net10.0/H.dll $R/p/$n/*.vb > $R/p/$n/$t.out 2>&1 & done; wait
for t in $@; do echo "##### $t"; cut -c1-500 $R/p/$n/$t.out; done
echo "(converted code: $R/p/$n/NAME.vb.TAG.cs)"
