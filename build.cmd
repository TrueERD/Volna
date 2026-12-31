@echo off
setlocal
pushd "%~dp0" || exit /b 1
dotnet publish "src\Volna\Volna.csproj" -c Release -r win-x64 --self-contained true -o "dist"
if errorlevel 1 (
    echo.
    echo Build failed. Install the .NET 10 SDK for Windows x64 and try again.
    echo https://dotnet.microsoft.com/download/dotnet/10.0
    popd
    pause
    exit /b 1
)
echo.
echo Ready: dist\Volna.exe
popd
exit /b 0
