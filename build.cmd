@echo off
rem BluRay Remux Studio (versione autonoma) - compilazione con il csc.exe di .NET Framework 4.x gia' presente in Windows.
rem Non scarica e non installa nulla. Ogni compilazione va in una cartella NUOVA autonomo\build\v-AAAAMMGG-HHMMSS
rem (mai sovrascritta: se esiste gia' la compilazione si ferma). Le build precedenti e la versione native\ restano intatte.
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo csc.exe di .NET Framework 4.x non trovato in %WINDIR%\Microsoft.NET. Compilazione impossibile.
  exit /b 2
)
set "ROOT=%~dp0"
pushd "%ROOT%"
set "D=%date%"
set "T=%time: =0%"
rem formato data italiano gg/mm/aaaa
set "STAMP=%D:~-4%%D:~3,2%%D:~0,2%-%T:~0,2%%T:~3,2%%T:~6,2%"
set "STAMP=%STAMP:/=%"
set "STAMP=%STAMP:.=%"
set "OUT=%ROOT%build\v-%STAMP%"
if exist "%OUT%" (
  echo La cartella %OUT% esiste gia': nessuna sovrascrittura. Riprovare tra un secondo.
  popd & exit /b 3
)
mkdir "%OUT%\tests"
mkdir "%OUT%\strumenti"
set CORE=src\Common.cs src\CopyCheck.cs src\Model.cs src\Disc.cs src\Bits.cs src\Ts.cs src\Codecs.cs src\MkvWriter.cs src\MkvReader.cs src\Digest.cs src\Remux.cs src\Analyzer.cs src\DoviDerivation.cs src\Compat.cs src\Verify.cs src\Job.cs src\Ffmpeg.cs src\Ac3Track.cs src\MediaFoundation.cs src\ConvMedia.cs src\ConvIso.cs src\ConvMkvIn.cs src\ConvMp4Out.cs src\ConvJob.cs src\ConvTranscode.cs src\Queue.cs src\QueueScan.cs src\QueueRunner.cs
set "REFS=/r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll"

echo [1/3] BluRayRemuxStudio.exe
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /warn:4 /codepage:65001 %REFS% /out:"%OUT%\BluRayRemuxStudio.exe" %CORE% src\MainForm.cs src\ConvPanel.cs src\QueuePanel.cs src\Program.cs
if errorlevel 1 (popd & exit /b 1)

echo [2/3] suite di test (tests\BrsAutoTests.exe)
"%CSC%" /nologo /target:exe /optimize+ /warn:4 /codepage:65001 %REFS% /out:"%OUT%\tests\BrsAutoTests.exe" %CORE% src\MainForm.cs src\ConvPanel.cs src\QueuePanel.cs tests\Synth.cs tests\Tests.cs tests\TestsAc3.cs tests\TestsCopy.cs tests\SynthMedia.cs tests\TestsConvert.cs tests\TestsQueue.cs
if errorlevel 1 (popd & exit /b 1)

echo [3/3] diagnosi ed estratto di collaudo (strumenti\BrsDiagnosi.exe, con la prova AC-3 su DLL FFmpeg LGPL)
"%CSC%" /nologo /target:exe /platform:x64 /optimize+ /warn:4 /codepage:65001 %REFS% /out:"%OUT%\strumenti\BrsDiagnosi.exe" %CORE% tools\Diagnosi.cs tools\Ac3Ita.cs tools\Confronta.cs tools\DtsProva.cs
if errorlevel 1 (popd & exit /b 1)
rem DLL FFmpeg UFFICIALI: build minima solo audio LGPL 2.1+ (ricetta ffmpeg-audio\ricetta, sorgente ffmpeg-audio\sorgente),
rem 4 DLL senza .exe, impronte verificate dall'app prima del caricamento (src\Ffmpeg.cs). Le DLL BtbN complete
rem (terze-parti\) NON vengono piu' copiate: restano solo come "DLL sostituite" per i test e per generare il DTS di prova.
set "FFU=%ROOT%ffmpeg-audio\ufficiali"
if exist "%FFU%\avcodec-63.dll" (
  mkdir "%OUT%\ffmpeg"
  for %%L in (avutil-61 swresample-7 avcodec-63 avfilter-12) do copy /b "%FFU%\%%L.dll" "%OUT%\ffmpeg\" >nul || (popd & exit /b 1)
  copy /b "%FFU%\SHA256SUMS.txt" "%OUT%\ffmpeg\" >nul
  xcopy /q /i "%FFU%\licenze" "%OUT%\ffmpeg\licenze" >nul || (popd & exit /b 1)
  copy /b "%ROOT%distribuzione\FFMPEG-LEGGIMI.txt" "%OUT%\ffmpeg\LEGGIMI-FFMPEG.txt" >nul || (popd & exit /b 1)
) else echo DLL FFmpeg ufficiali assenti: l'opzione AC-3 italiana risultera' non disponibile in questa build.
mkdir "%OUT%\tests\fixtures"
copy /b "%ROOT%tests\fixtures\*.bin" "%OUT%\tests\fixtures\" >nul

echo Compilazione completata: %OUT%\BluRayRemuxStudio.exe
echo BUILD_DIR=%OUT%
popd
exit /b 0
