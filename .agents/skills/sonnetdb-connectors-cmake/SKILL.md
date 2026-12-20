---
name: sonnetdb-connectors-cmake
description: Check Windows SonnetDB C and Java connectors with CMake, NativeAOT, JNI or JDK 21 FFM. Use for toolchain diagnosis, compilation and quickstarts. For Linux containers use sonnetdb-docker-language-build.
---

# Windows C and Java connectors

Start in the SonnetDB root with PowerShell 7+. Read the relevant connector README and CMakeLists.txt. For a review, inspect the files without building. For a toolchain check run only the first block.

~~~powershell
.\.agents\skills\sonnetdb-connectors-cmake\scripts\check-sonnetdb-connectors.ps1
~~~

The [helper](scripts/check-sonnetdb-connectors.ps1) checks PATH and uses vswhere for Visual Studio and bundled CMake. Confirm the generator in the detected CMake and the C++ workload. Do not assume an edition or install missing tools. Select the SDK using [global.json](../../../global.json), independently of the target framework.

## Run only the requested check

Use a fresh ID per build under `artifacts/connectors/runs/`. Run each example separately with a bounded process and a fresh PowerShell session rooted in the repository. The helper isolates final outputs, while .NET bin/obj can still be shared. Avoid overlapping builds of the same project.

- JDK 21 only, including preview FFM and the Java example. No native calls.

~~~powershell
.\.agents\skills\sonnetdb-connectors-cmake\scripts\check-sonnetdb-connectors.ps1 -RunId ([guid]::NewGuid().ToString('N')) -RunJavaCompile
~~~

- NativeAOT publish plus Java FFM example without CMake. Requires a Windows native linker, the SDK and JDK 21. Use only `-RunNativePublish` if just the DLL is needed.

~~~powershell
.\.agents\skills\sonnetdb-connectors-cmake\scripts\check-sonnetdb-connectors.ps1 -RunId ([guid]::NewGuid().ToString('N')) -RunNativePublish -RunJavaCompile -RunJavaFfmQuickstart
~~~

- C and Java builds plus Java JNI and FFM quickstarts. Use `Visual Studio 17 2022` for an installed VS 2022 generator. Java needs the actual DLL as `SONNETDB_JAVA_NATIVE_LIBRARY` and FFM needs `SONNETDB_JAVA_BUILD_FFM=ON`.

~~~powershell
.\.agents\skills\sonnetdb-connectors-cmake\scripts\check-sonnetdb-connectors.ps1 -RunId ([guid]::NewGuid().ToString('N')) -RunCMake -VisualStudioGenerator 'Visual Studio 18 2026'
~~~

Before any quickstart, point the child process's `TEMP` and `TMP` to an existing task-only directory. For Java also check `java.io.tmpdir`. A C build only creates the C example. For a requested C smoke run, verify the current build's `Release/sonnetdb_quickstart.exe` and adjacent DLL and run that executable separately.

Stop dependent steps on nonzero exit, missing output or timeout. Report the tool versions, run ID, artifacts, first actionable error and separate results for compilation, publish, JNI, FFM and C execution. A check blocked by a missing tool does not invalidate independent checks. Track sample data and clean only verified task-owned outputs.
