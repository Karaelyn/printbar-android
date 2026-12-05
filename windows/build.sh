#!/bin/sh
# Compilation croisée depuis Linux (Roslyn du SDK .NET + assemblies de référence .NET Framework 4.8 de Mono).
# Sous Windows : dotnet build windows/PrintBar.csproj -c Release
set -e
cd "$(dirname "$0")"
R=/usr/lib/mono/4.8-api
CSC=$(ls /usr/lib/dotnet/sdk/*/Roslyn/bincore/csc.dll | tail -1)
mkdir -p out
dotnet "$CSC" -nologo -noconfig -nostdlib -langversion:latest \
  -target:winexe -platform:anycpu -optimize+ -win32manifest:src/app.manifest -out:out/PrintBar.exe \
  -r:$R/mscorlib.dll -r:$R/System.dll -r:$R/System.Core.dll -r:$R/System.Drawing.dll \
  -r:$R/System.Windows.Forms.dll -r:$R/System.Net.Http.dll -r:$R/System.Web.Extensions.dll \
  -r:$R/Microsoft.CSharp.dll -r:$R/Facades/System.Runtime.dll -r:$R/Facades/System.Threading.Tasks.dll \
  src/*.cs
