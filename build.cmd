@echo off
rem 只编译。自定义游戏路径： build.cmd -p:GameFolder="D:\Steam\steamapps\common\Casualties Unknown"
cd /d "%~dp0"
dotnet build -c Release --nologo %*
