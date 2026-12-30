@echo off
rem Start GPU Widget without a console window.
where pythonw >nul 2>nul
if %errorlevel%==0 (
    start "" pythonw "%~dp0gpu_widget.py"
) else (
    where python >nul 2>nul
    if %errorlevel%==0 (
        start "" /min python "%~dp0gpu_widget.py"
    ) else (
        echo Python was not found on PATH. Install it from https://www.python.org/downloads/
        pause
    )
)