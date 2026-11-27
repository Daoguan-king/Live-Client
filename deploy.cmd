@echo off
rem 编译并复制 Live.dll 到 BepInEx/plugins/Live/
cd /d "%~dp0"
dotnet build -c Release --nologo -p:Deploy=true %*
