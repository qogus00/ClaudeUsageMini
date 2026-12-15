@echo off
chcp 65001 >nul
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Security.dll /resource:src_logo.png,logo.png /out:ClaudeUsageMini.exe ClaudeUsageMini.cs
if errorlevel 1 (echo 빌드 실패 & pause & exit /b 1)
echo 빌드 완료: ClaudeUsageMini.exe
pause
