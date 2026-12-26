@echo off
rem BattleBoard launcher -- this PC is ARM64 Windows; raylib ships x64 natives
rem only, so the app must run on the x64 .NET runtime (emulated).
cd /d "%~dp0" || exit /b 1
rem Check linked CombatAI sources even if a previous build already exists.
dotnet build -c Debug || exit /b 1
"C:\Program Files\dotnet\x64\dotnet.exe" "bin\Debug\net10.0\BattleBoard.dll" %*
