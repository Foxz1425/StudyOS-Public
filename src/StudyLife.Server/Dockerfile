# SPDX-FileCopyrightText: 2026 Lukas Körber
# SPDX-License-Identifier: AGPL-3.0-only

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5 AS base
WORKDIR /app
EXPOSE 8080
ENV TZ=Europe/Berlin
# The aspnet:10.0 base image sets ASPNETCORE_HTTP_PORTS=8080 itself, which then competes
# with the ASPNETCORE_URLS=http://+:8080 every deploy target (docker-compose.yml, k8s/01-
# config-and-secret.yaml) sets explicitly - functionally identical, but ASP.NET Core logs a
# "Overriding HTTP_PORTS... binding to values defined by URLS instead" warning on every
# startup about the redundancy. Clearing it here (not touching the deliberately-set
# ASPNETCORE_URLS convention) removes the competing source instead of the established one.
ENV ASPNETCORE_HTTP_PORTS=
# curl isn't included in the minimal aspnet runtime image, but docker-compose.yml's
# healthcheck relies on it to probe the running container from the inside. espeak-ng
# (+ its libespeak-ng.so.1) is StudyLife.Tts's phonemizer for the "read note aloud"
# feature - resolved dynamically at runtime via NativeLibrary.SetDllImportResolver,
# not linked at build time, so no -dev package is needed here. libgomp1 is the OpenMP
# runtime StudyLife.Stt's bundled whisper.cpp native library needs - confirmed missing via
# a plain "dotnet <app>.dll" run failing with "Failed to load native whisper library",
# root-caused with ldd showing "libgomp.so.1 => not found" against the Whisper.net.Runtime
# package's linux-x64 .so.
# Piper voice models are ~15-70MB binary ONNX files - not checked into this repo (would
# bloat every clone/diff forever), pulled from Hugging Face at image build time instead, the
# same way the base image itself and NuGet packages are already external build-time
# dependencies. PiperVoiceRegistry expects "{lang}.onnx" + "{lang}.onnx.json" pairs here.
# Only de+en baked in (~126MB) - deliberate: 21 of the app's 26 languages have a Piper voice,
# but baking in all of them adds ~1.2GB to an image every self-hoster pulls (Pi cluster/ARM
# VPS included), a cost not everyone needs. Every other language falls back to the browser's
# own Web Speech API client-side (see index.html's speakText + Notes.razor) - full native
# coverage for the remaining 19 is a possible future addition, not required for the feature
# to work everywhere. See docs/TTS-VOICES.md for each voice's license.
# Whisper GGML model for voice dictation (DictationController/StudyLife.Stt) - same "pull at
# build time, don't check in" reasoning as the Piper voices above. Multilingual "base" (~148MB),
# not "tiny" (~78MB): measured directly against real demo note content (technical study
# vocabulary, e.g. "Eigenvektoren", "Diagonalisierbarkeit") round-tripped through the existing
# Piper voice - tiny produced visibly garbled output ("die er kronolisierbarkeit prüfen"), base
# was clearly more usable ("diagonalisierbarkeit prüfen") at no measurable inference-time cost
# on this hardware class. A measured choice, not a guess deferred to a later step.
RUN apt-get update && apt-get install -y --no-install-recommends curl espeak-ng libgomp1 && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/tts-voices \
    # Pinned to a piper-voices commit and checksum-verified (2026-09 audit M4): resolve/main is
    # mutable, so the upstream owner (or an account compromise) could change ~275 MB of model bytes
    # that end up executing inside this image without anyone here noticing. The sha256 values are
    # HuggingFace's own LFS object ids for the .onnx files and locally computed for the two JSON
    # sidecars; bump commit + sums together when upgrading a voice.
    && curl -fsSL -o /app/tts-voices/de.onnx https://huggingface.co/rhasspy/piper-voices/resolve/39ab474be869e9181350af6a65e4953eef67aaa0/de/de_DE/thorsten/low/de_DE-thorsten-low.onnx \
    && curl -fsSL -o /app/tts-voices/de.onnx.json https://huggingface.co/rhasspy/piper-voices/resolve/39ab474be869e9181350af6a65e4953eef67aaa0/de/de_DE/thorsten/low/de_DE-thorsten-low.onnx.json \
    && curl -fsSL -o /app/tts-voices/en.onnx https://huggingface.co/rhasspy/piper-voices/resolve/39ab474be869e9181350af6a65e4953eef67aaa0/en/en_US/amy/low/en_US-amy-low.onnx \
    && curl -fsSL -o /app/tts-voices/en.onnx.json https://huggingface.co/rhasspy/piper-voices/resolve/39ab474be869e9181350af6a65e4953eef67aaa0/en/en_US/amy/low/en_US-amy-low.onnx.json \
    && mkdir -p /app/stt-model \
    && curl -fsSL -o /app/stt-model/ggml-base.bin https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.bin \
    && printf '%s  %s\n' \
        9ac27fad17cec5c1a791161976a64f026f16fc058b400b1fea62565b8b2cf375 /app/tts-voices/de.onnx \
        df38e892ed949f62d0c40978bc666de0b341c5f7921840ae7c72f4df8e8ffa05 /app/tts-voices/de.onnx.json \
        a5a91abb7de0f104358a25aded480ddacf1ff0762886325886ec406a2e86aab3 /app/tts-voices/en.onnx \
        2250a9a605b8dc35a116717fadc5056695dd809e34a15d02f72a0f52d53d3ebb /app/tts-voices/en.onnx.json \
        60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe /app/stt-model/ggml-base.bin \
        | sha256sum -c -

FROM base AS final
# TARGETARCH is set automatically by "docker buildx build --platform ..." (amd64/arm64) -
# publish/{amd64,arm64} are architecture-specific outputs from the CI publish job, so each
# image variant gets binaries matching its own architecture instead of a shared RID-agnostic
# (or worse, wrong-RID) build.
ARG TARGETARCH
COPY publish/${TARGETARCH} .
# Don't run as root - .NET images have shipped their own "app" user (UID 1654) since .NET 8;
# a custom user would only collide with the Ubuntu Noble base image's GIDs (1000 is
# already taken there). chown BEFORE the VOLUME declaration so the ownership is baked into the
# image layer: a freshly created named volume (docker-compose.yml: studylife-data) picks up
# both content AND ownership from the image on its first mount. Watch out for EXISTING deployments:
# a volume already populated with root-owned files keeps that ownership - there, a one-time
#   docker run --rm -v studylife-data:/d alpine chown -R 1654:1654 /d
# is needed, otherwise the app user can no longer write to the SQLite DB.
RUN mkdir -p /app/app_data && chown -R app:app /app/app_data
VOLUME ["/app/app_data"]
USER app
# Audit finding O6: no HEALTHCHECK existed here before - docker-compose.scale.yml's own
# "healthcheck:" blocks always take precedence over this per-service, so this default only
# actually matters for the ONE deploy shape that has no orchestrator-level probe of its own at
# all: a plain "docker run" single container (README's Deployment section), which combines the
# web AND worker roles (Worker:Enabled defaults true, self-migrating - the k8s-only
# wait-for-migrations startup hazard documented on k8s/05-worker.yaml's startupProbe doesn't
# apply here). That container genuinely serves real DB-backed traffic, so /healthz/ready
# (HealthController, real SELECT 1) is the right default - not the dependency-free /healthz/live
# (that distinction only matters for the worker-only k8s Deployment, which never consults this
# image-level default anyway, see k8s/05-worker.yaml). curl is already installed above.
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -f http://localhost:8080/healthz/ready || exit 1
ENTRYPOINT ["dotnet", "StudyLife.Server.dll"]
