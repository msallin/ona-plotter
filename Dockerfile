# syntax=docker/dockerfile:1.7
#
# Multi-stage build for OnaPlotter as a standalone web server. Two
# AOTs in play - WASM AOT compiles the Blazor client to WebAssembly
# (slow), NativeAOT compiles the Kestrel host to a self-contained
# native binary. Both stages use Ubuntu (glibc): emscripten's wasm-opt
# crashes under musl, and the NativeAOT host must link against the same
# libc it runs on. The runtime stage is the chiseled runtime-deps image
# (no shell, no package manager, non-root).
#
# Image layout: /app/OnaPlotter.Server (the native binary) and
# /app/wwwroot (the Blazor static bundle). The host reads SK_SERVER_URL
# and BASE_HREF env vars at startup and templates wwwroot/appsettings.json
# and wwwroot/index.html before the first request - see
# OnaPlotter.Server/Program.cs ApplyRuntimeConfig.
#
# Run (without SK_SERVER_URL the app asks http://localhost:3000, which
# reaches a server on the browser's own device only):
#   docker run -p 8080:8080 \
#     -e SK_SERVER_URL=https://my-sk:3000 \
#     ghcr.io/msallin/ona-plotter:<version>

ARG DOTNET_VERSION=11.0
# The exact SDK global.json pins (rollForward: disable). The floating
# sdk:11.0 tag moves on with every SDK release, and any SDK other than
# the pinned one refuses to build the solution.
ARG DOTNET_SDK_VERSION=11.0.101

# -------- Build stage --------
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_SDK_VERSION}-resolute AS build

# NativeAOT needs clang + zlib1g-dev; nodejs + npm run the esbuild
# minify/bundle targets in OnaPlotter.csproj; python3 is required by
# the emscripten toolchain that WASM AOT drives.
RUN apt-get update \
 && apt-get install -y --no-install-recommends clang zlib1g-dev nodejs npm python3 \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /src

# JS deps first - small layer, rarely changes once esbuild + lint
# tooling pins are stable. Restored before .NET so an esbuild bump
# doesn't bust the dotnet restore cache.
COPY package.json package-lock.json ./
RUN npm ci --omit=optional

# .NET restore next, again as its own layer. Copying just the
# project and package files (not sources) lets a code change reuse the
# restored package cache. Both projects import OnaPlotter.PublishAssets.targets,
# so it has to be there for the restore to evaluate them.
# CI=true makes every restore keep to packages.lock.json
# (Directory.Build.props).
ENV CI=true
COPY OnaPlotter.slnx global.json Directory.Build.props Directory.Packages.props ./
COPY OnaPlotter/OnaPlotter.csproj OnaPlotter/packages.lock.json OnaPlotter/OnaPlotter.PublishAssets.targets OnaPlotter/
COPY OnaPlotter.Server/OnaPlotter.Server.csproj OnaPlotter.Server/packages.lock.json OnaPlotter.Server/
RUN dotnet workload install wasm-tools --skip-manifest-update \
 && dotnet restore OnaPlotter.Server/OnaPlotter.Server.csproj

# Source. Order keeps the layer cache: only this and later layers
# rebuild on a source change.
# scripts/ holds the Node helpers the Release publish pipeline runs.
COPY scripts/ scripts/
COPY OnaPlotter/ OnaPlotter/
COPY OnaPlotter.Server/ OnaPlotter.Server/

# Publish. Hits both AOTs in one invocation:
#   1. OnaPlotter (the WASM client) - IL to WebAssembly,
#      InvariantGlobalization + WasmStripILAfterAOT from its own
#      csproj.
#   2. OnaPlotter.Server (the Kestrel host) - IL to native code
#      for the container arch, single-file self-contained.
# Both projects compile ahead of time on a Release publish, so this is
# the only switch needed. The client's post-publish pipeline
# (minify, interop bundle, service worker precache list + CACHE_NAME)
# runs from OnaPlotter.PublishAssets.targets, imported by the Server
# project.
RUN dotnet publish OnaPlotter.Server/OnaPlotter.Server.csproj \
    -c Release \
    -o /app/publish

# Fail the image unless the worker is stamped and precaches the runtime:
# an unstamped worker cannot boot offline after an update.
RUN node scripts/stamp-cache-name.mjs --verify /app/publish/wwwroot/service-worker.js

# -------- Runtime stage --------
FROM mcr.microsoft.com/dotnet/runtime-deps:${DOTNET_VERSION}-resolute-chiseled

WORKDIR /app

# --chown so the non-root user can write templated wwwroot files
# at container start. ApplyRuntimeConfig mutates appsettings.json
# and index.html from env vars; both live under wwwroot.
COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 8080

# runtime-deps sets APP_UID=1654 as a non-root user. Reuse
# it rather than running as root.
USER $APP_UID

# Native binary; no `dotnet` prefix because PublishAot produces a
# self-contained executable.
ENTRYPOINT ["./OnaPlotter.Server"]
