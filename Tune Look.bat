@echo off
rem Drag a take (.mp4) onto this file. Blender opens on the take with the Look sliders on the right
rem (Lightroom's controls: Temperature, Exposure, Contrast, Highlights, Shadows ...). Drag them, the picture updates.
rem Ctrl+S to save, then close Blender: your values become the look (the look picked in the Look window, looks\_active.txt) for every edit.
if "%~1"=="" (echo Drag a take .mp4 onto this file. & pause & exit /b)
set "BL=%~dp0..\Blender\blender-5.2.3\blender.exe"
set "LOOKNAME=evening"
if exist "%~dp0looks\_active.txt" set /p LOOKNAME=<"%~dp0looks\_active.txt"
set "LOOK=%~dp0looks\%LOOKNAME%.json"
set "EDIT=%~dp1..\edit"
set "GRADE=%EDIT%\%~n1_grade.blend"
echo Building the grade file for %~nx1 ...
"%BL%" -b --factory-startup -P "%~dp0grade_take.py" -- --take "%~f1" --look "%LOOK%" --out "%EDIT%" --no-render > "%TEMP%\tune_look.log" 2>&1
if not exist "%GRADE%" (echo Could not build the grade file. See %TEMP%\tune_look.log & pause & exit /b)
echo Blender is open. Tune the sliders, Ctrl+S, then close Blender.
"%BL%" --factory-startup "%GRADE%" -P "%~dp0tune_ui.py"
"%BL%" -b --factory-startup -P "%~dp0grade_take.py" -- --take "%~f1" --look "%LOOK%" --look-from "%GRADE%" >> "%TEMP%\tune_look.log" 2>&1
echo.
echo Look saved to %LOOK%:
type "%LOOK%"
pause
