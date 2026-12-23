#!/bin/bash
# suite.sh WORKTREE TAG : build + full test suite in 3 parallel shards (about 4 minutes)
R=$(cd "$(dirname "$0")" && pwd); O=$R/s.$2; cd $1
dotnet build Tests/Tests.csproj -f net10.0 -v q > $O.build 2>&1 || { grep error $O.build | sort -u | head; exit 1; }
i=0; for f in "FullyQualifiedName~Tests.VB" "FullyQualifiedName!~Tests.VB&FullyQualifiedName~SelfVerifying" "FullyQualifiedName!~Tests.VB&FullyQualifiedName!~SelfVerifying"; do i=$((i+1)); dotnet test Tests/Tests.csproj -f net10.0 --no-build --filter "$f" > $O.$i.log 2>&1 & done; wait
grep -hE "^(Passed|Failed)!|^\s+Failed " $O.?.log
