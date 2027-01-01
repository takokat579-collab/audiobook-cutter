# AudioBook Cutter 3

Find a spoken phrase in a long recording, listen to it in context and export the exact passage. AudioBook Cutter is a Windows x64 desktop editor with a Russian interface. It runs speech recognition locally using whisper.cpp.

## Workflow

1. Choose **Добавить аудио**. To edit by time alone, select **Только обрезка** before opening a file.
2. Search the transcript and double-click a match to listen. Press F2 to correct a line.
3. Scroll over the waveform to move through the recording. Hold Ctrl while scrolling to zoom. Drag the yellow handles or enter timestamps.
4. Choose **Сохранить как…** to select a format and destination. Use WAV or FLAC when precise boundaries matter.

Recognition can miss words in songs, noisy recordings and multilingual speech. Check the audio before exporting.

## Build on Windows x64

Use a writable directory and .NET Framework 4.8. The build script expects the 64-bit Framework compiler and netstandard.dll in the Framework64 v4.0.30319 directory.

1. Extract the .NET Standard 2.0 assemblies from [NAudio.Core 2.2.1](https://www.nuget.org/packages/NAudio.Core/2.2.1) and [NAudio.Wasapi 2.2.1](https://www.nuget.org/packages/NAudio.Wasapi/2.2.1). Place both DLLs beside Program.cs.
2. Run build.cmd. It creates AudioBook Cutter.exe alongside the sources.
3. Put the x64 [libsndfile](https://github.com/libsndfile/libsndfile/releases) library (tested with 1.2.2) beside the executable as sndfile.dll. Include its runtime dependencies.
4. For transcription, put [whisper-cli.exe and its matching DLLs](https://github.com/ggml-org/whisper.cpp/releases) in a Whisper subfolder. Add the [multilingual small model](https://huggingface.co/ggerganov/whisper.cpp/blob/main/ggml-small.bin) as Whisper/ggml-small.bin.
5. Launch AudioBook Cutter.exe. Codec support depends on Windows and the input file.

## Privacy and contributions

Cache contains local audio and transcript data. Session settings can contain file paths. Keep these out of commits and issue reports. Close the app before clearing cached recordings. Clearing the cache requires reprocessing.

For bug reports, include Windows version, audio format, duration, language, steps and expected result. Please use synthetic examples instead of private recordings. External dependencies and models retain their respective licenses.
