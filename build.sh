#!/bin/sh
# Build Win11Builder.exe bằng Mono (mcs). Kết quả chạy trên Windows với .NET Framework 4.x
cd "$(dirname "$0")"
mcs -sdk:4.5 -codepage:utf8 -target:winexe -optimize+ -platform:anycpu -win32icon:app.ico -out:Win11Builder.exe \
  -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.IO.Compression.dll -r:System.IO.Compression.FileSystem.dll \
  -r:System.Web.Extensions.dll -r:Microsoft.CSharp.dll -r:System.Core.dll -r:System.dll Program.cs
