# syntax=docker/dockerfile:1.7

ARG NODE_IMAGE=node:24-bookworm-slim
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0
ARG DOTNET_BUILD_TOOL_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime:10.0
# Server 以 net11.0 发布，运行层也必须提供对应的共享框架。
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0

# SonnetDB 多阶段 Docker 构建。基础镜像可由构建参数替换，目标 CPU 架构由 Compose 的 platform 传入。
# Build from the repository root:
#   docker build -f src/SonnetDB/Dockerfile -t iotsharp/sonnetdb .
#
# Run:
#   docker run -p 5080:5080 -v sonnetdb-data:/data iotsharp/sonnetdb

FROM --platform=$BUILDPLATFORM ${NODE_IMAGE} AS node-tooling
FROM --platform=$BUILDPLATFORM ${DOTNET_BUILD_TOOL_RUNTIME_IMAGE} AS dotnet-build-tool-runtime

# Web 和托管代码在构建机架构上生成，避免在 QEMU 中执行 Node 与 .NET SDK。
FROM --platform=$BUILDPLATFORM ${DOTNET_SDK_IMAGE} AS build
WORKDIR /repo

# Core 的字典编译器运行在 net10.0，SDK 镜像同时保留 net11.0 编译工具链。
COPY --from=dotnet-build-tool-runtime /usr/share/dotnet/shared/Microsoft.NETCore.App/ /usr/share/dotnet/shared/Microsoft.NETCore.App/

COPY --from=node-tooling /usr/local/bin/ /usr/local/bin/
COPY --from=node-tooling /usr/local/lib/node_modules/ /usr/local/lib/node_modules/

# Keep npm/npx as symlinks to the npm package entrypoints.
# Copying single files from another stage can dereference symlinks and break relative requires.
RUN ln -sf ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
    && ln -sf ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx

# Fail fast if Node/NPM wiring is broken in this stage.
RUN node -v && npm -v

# Copy build config and .csproj files first to maximize Docker layer cache for restore.
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY eng/image-codec-notices.targets eng/
COPY .config/dotnet-tools.json .config/
COPY src/SonnetDB/SonnetDB.csproj src/SonnetDB/
COPY src/SonnetDB.Core/SonnetDB.Core.csproj src/SonnetDB.Core/
COPY src/SonnetDB.DocumentParsing/SonnetDB.DocumentParsing.csproj src/SonnetDB.DocumentParsing/
COPY src/SonnetDB.Protocol/SonnetDB.Protocol.csproj src/SonnetDB.Protocol/
COPY extensions/IoTSharp.CoAP.NET/CoAP.NET/CoAP.NET.csproj extensions/IoTSharp.CoAP.NET/CoAP.NET/
COPY extensions/IoTSharp.CoAP.NET/CoAP.NET.SourceGeneration/CoAP.NET.SourceGeneration.csproj extensions/IoTSharp.CoAP.NET/CoAP.NET.SourceGeneration/
# MQTTnet.AspNetCore.Routing is consumed as a git-submodule ProjectReference (M28 P5b #242).
# Its two boundary props (Directory.Build.props / Directory.Packages.props) turn CPM OFF so the
# vendored library keeps its inline package versions; copy them alongside the csproj for restore.
COPY extensions/MQTTnet.AspNetCore.Routing/Directory.Build.props extensions/MQTTnet.AspNetCore.Routing/Directory.Packages.props extensions/MQTTnet.AspNetCore.Routing/
COPY extensions/MQTTnet.AspNetCore.Routing/Source/MQTTnet.AspNetCore.Routing.csproj extensions/MQTTnet.AspNetCore.Routing/Source/
COPY extensions/MQTTnet.AspNetCore.Routing/SourceGeneration/MQTTnet.AspNetCore.Routing.SourceGeneration.csproj extensions/MQTTnet.AspNetCore.Routing/SourceGeneration/

RUN dotnet restore src/SonnetDB/SonnetDB.csproj
RUN dotnet tool restore

# Copy full source and assets needed for the actual build.
COPY llms.txt llms-full.txt ./
COPY src/SonnetDB/ src/SonnetDB/
COPY src/SonnetDB.Core/ src/SonnetDB.Core/
COPY src/SonnetDB.DocumentParsing/ src/SonnetDB.DocumentParsing/
COPY src/SonnetDB.Protocol/ src/SonnetDB.Protocol/
COPY extensions/IoTSharp.CoAP.NET/ extensions/IoTSharp.CoAP.NET/
COPY extensions/MQTTnet.AspNetCore.Routing/ extensions/MQTTnet.AspNetCore.Routing/
COPY docs/ docs/
COPY licenses/image-codecs/ licenses/image-codecs/
COPY web/ web/

RUN rm -rf src/SonnetDB/wwwroot/help \
    && DOTNET_ROLL_FORWARD=Major dotnet tool run jekyllnet build --source docs --destination src/SonnetDB/wwwroot/help

RUN dotnet publish src/SonnetDB/SonnetDB.csproj \
    -c Release \
    -p:BuildAdminUi=true \
    -o /app/publish

# 运行镜像遵循 Compose 传入的 TARGETPLATFORM，可构建 linux/amd64 或 linux/arm64。
FROM --platform=$TARGETPLATFORM ${DOTNET_RUNTIME_IMAGE} AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish ./
COPY --from=build /repo/src/SonnetDB/appsettings.Container.json ./appsettings.json

# 把源码里的知识库素材随镜像一起发布，让 CopilotDocsIngestionService /
# CopilotSkillsIngestionService 在容器首次启动时即可把 docs / 技能向量化进
# `__copilot__.docs` / `__copilot__.skills`，无需挂载额外卷。
# 默认 Roots 是 ["./docs", "./web/help", "./src/SonnetDB/wwwroot/help"]，
# 默认 Skills.Root 是 "./copilot/skills"，工作目录为 /app，所以拷贝到这两个相对路径下即可。
COPY docs/ /app/docs/
COPY copilot/ /app/copilot/

RUN mkdir -p /data

EXPOSE 5080

ENTRYPOINT ["dotnet", "SonnetDB.dll"]
