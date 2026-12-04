@echo off
rem Drag the chosen takes (one per segment) onto this file. They are joined in FILE-NAME order,
rem trimmed to the first and last word, cleaned with the Sound check's voice settings (voice_profile.json beside the
rem takes), pauses tightened (the list is in podcast_pauses.txt, with possible misspeaks to check by ear; add
rem --no-trim to the last line to keep the pauses as spoken), set to -16 LUFS, and saved as podcast.wav + podcast.mp3
rem in a "podcast" folder beside the takes folder. Music: also drop a file named music... (played on its own after
rem part 1) and / or bed... (quietly under the voice); set where and how loud on the MUSIC line below.
rem Name segment scripts part1, part2, ... so the order is right.
if "%~1"=="" (echo Drag one take per segment onto this file. & pause & exit /b)
set "BL=%~dp0..\Blender\blender-5.2.3\blender.exe"
rem Runs Blender through run_fast.ps1 (no Windows power throttling, Above Normal priority) when it is there.
set "RUN="
if exist "%~dp0..\Blender\tools\run_fast.ps1" set RUN=powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\Blender\tools\run_fast.ps1"
set MUSIC=--music-after 1 --music-start 0 --music-len 600 --music-db -2 --bed-db -24
set ARGS=
:loop
if "%~1"=="" goto run
set ARGS=%ARGS% --seg "%~1"
shift
goto loop
:run
%RUN% "%BL%" -b --factory-startup -P "%~dp0edit_podcast.py" -- --sort --clean %MUSIC% %ARGS%
echo.
echo Done. Check the length line above against 7-9 minutes.
pause
