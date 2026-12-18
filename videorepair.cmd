@echo off
rem Runs the CLI without the "dotnet run --project ... --" prefix:
rem   videorepair repair "broken.mp4" --reference "good.mp4" --verify
dotnet run --project "%~dp0src\VideoRepairer.Cli" -- %*
