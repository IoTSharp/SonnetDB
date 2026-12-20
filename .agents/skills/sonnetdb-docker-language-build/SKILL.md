---
name: sonnetdb-docker-language-build
description: Test SonnetDB Go, Rust or Python connectors and Linux native libraries in Docker when requested or host tools are unavailable. For Windows CMake, JNI or FFM use sonnetdb-connectors-cmake.
---

# SonnetDB connectors in Linux containers

From the repository root, check the selected connector's README, source and toolchain. Prefer available local tools unless Docker is requested. Verify Docker and the selected Linux image before running. Keep a finite timeout and an identifiable container per check. Do not install tools or change Docker settings without authorization.

## Codec only

Run the setup and one matching command per check. Use an available image with GNU timeout, honoring project pins. Record the generated name. Bound the Docker client separately (for example, 120 seconds). On interruption check the container by its exact name and label before stopping it. These checks need no native database.

~~~powershell
$src = (Resolve-Path -LiteralPath './connectors').Path
$name = 'sonnet-codec-' + [guid]::NewGuid().ToString('N')
$options = @('run','--rm','--pull','never','--name',$name,'--label',"codex-check=$name",'--network','none','--cpus','2')
Write-Output $name
~~~

~~~powershell
docker @options -v "${src}/go:/src:ro" -w /src golang:1.25 timeout 90s go test -v frame.go frame_test.go
~~~

~~~powershell
docker @options -v "${src}/python:/src:ro" -w /src python:3.13 timeout 90s python -B -m unittest discover -s tests -p test_frame.py
~~~

~~~powershell
docker @options -v "${src}/rust:/src:ro" -w /src rust:1 timeout 90s sh -ec 'rustc --edition=2021 --test src/frame.rs -o /tmp/frame-tests && /tmp/frame-tests'
~~~

## Native ABI and quickstarts

Verify the architecture and provenance of `SonnetDB.Native.so`. Mount its own directory read-only at `/native`. Keep the connector and needed headers in the same relative layout as the checkout. Use a fresh container-local writable copy for Cargo.lock or other generated files. Do not expose the host profile, credentials, publishing material or production configuration.

| From the matching connector directory | Environment and inputs | Run only what is requested |
| --- | --- | --- |
| Go | Include `../c/include` and a C compiler. Set `CGO_ENABLED=1`, `CGO_LDFLAGS=-L/native` and `LD_LIBRARY_PATH=/native`. | `go test ./...` or `go run ./examples/quickstart` |
| Rust | [build.rs](../../../connectors/rust/build.rs) requests the native link. Set `SONNETDB_NATIVE_LIB_DIR=/native` and `LD_LIBRARY_PATH=/native`. | `cargo test --offline` or `cargo run --offline --example quickstart` |
| Python | Set `SONNETDB_NATIVE_LIBRARY=/native/SonnetDB.Native.so`. | `python -B -m unittest discover -s tests` or `python -B examples/quickstart.py` |

If a fresh library is needed, select a Linux SDK matching [global.json](../../../global.json), with the required NativeAOT compiler, linker and zlib headers. Use a disposable source workspace with the tracked build inputs and intended local changes. From its root run:

~~~sh
dotnet publish embedded/native/SonnetDB.Native/SonnetDB.Native.csproj -c Release -r linux-x64 --self-contained true -p:PublishAot=true -o /out
~~~

For a CMake-specific request, configure `connectors/c` with `-DSONNETDB_C_RID=linux-x64 -DCMAKE_BUILD_TYPE=Release`, build in a fresh directory and locate `native/linux-x64/publish/SonnetDB.Native.so` below it. Verify the library before use.

Report the image, platform, command, exit status and first meaningful error per check. Separate codec tests, native linking and quickstart execution. On timeout check the exact container and recover only this run's resources. Missing native prerequisites leave the ABI check blocked.
