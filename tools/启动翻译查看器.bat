@echo off
cd /d "%~dp0"
where py >nul 2>nul
if not errorlevel 1 (
    py -3 translator_viewer.py
) else (
    python translator_viewer.py
)
if errorlevel 1 (
    echo.
    echo Python 3 with tkinter is required. Please install Python or check the error above.
    pause
)
