@echo off
rem Drag one or more takes onto this file: a first-pass edit of each, in the "edit" folder beside the takes folder.
rem   <take>_16x9.mp4 (YouTube, subtitles in <take>_16x9.srt) and <take>_9x16.mp4 (Shorts/Reels/TikTok, captions burned in)
rem Punch-in cuts follow your face and land where sentences start; the look is looks\webcam_warm.json.
rem To remove a stumble, run make_edit.py from a command line with --cut 45.6-51.1 (take seconds).
if "%~1"=="" (echo Drag one or more takes onto this file. & pause & exit /b)
set "PY=%~dp0..\Blender\tts\.venv\Scripts\python.exe"
if not exist "%PY%" set "PY=%~dp0tts\.venv\Scripts\python.exe"
"%PY%" "%~dp0make_edit.py" %*
echo.
pause
