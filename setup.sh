#!/bin/bash
# setup.sh TAG WORKTREE : (re)build the harness for a checkout. Prints "BUILD OK" or the errors.
R=$(cd "$(dirname "$0")" && pwd); W=$(cd "$2" && pwd); mkdir -p $R/h/$1; cp $R/Program.cs $R/h/Program.cs
cat > $R/h/$1/H.csproj <<X
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>disable</ImplicitUsings><Nullable>disable</Nullable><SatelliteResourceLanguages>en</SatelliteResourceLanguages></PropertyGroup>
<ItemGroup><Compile Include="../Program.cs"/><ProjectReference Include="$W/CodeConverter/CodeConverter.csproj"/><PackageReference Include="Microsoft.Bcl.AsyncInterfaces" Version="9.0.0"/></ItemGroup></Project>
X
o=$(dotnet build $R/h/$1/H.csproj -v q 2>&1); if [ $? = 0 ]; then echo BUILD OK; else echo "$o" | grep error | sort -u | head; exit 1; fi
