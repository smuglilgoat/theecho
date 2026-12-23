# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0

# Dalamud dev libraries (API 15 / 15.0.4.3 at the pinned distrib commit) are
# required by Dalamud.NET.Sdk for reference assemblies and packaging.
ARG DALAMUD_DISTRIB_COMMIT=6325c2ca65e59584ca56a090f77c45ad6cd93b27
ARG DALAMUD_DISTRIB_SHA256=e91ca4fc52599221dd754f54c9c965b17ca8329479047b7da75f44082cdcea96

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl unzip \
    && rm -rf /var/lib/apt/lists/*

RUN mkdir -p /opt/dalamud \
    && curl -fsSL "https://raw.githubusercontent.com/goatcorp/dalamud-distrib/${DALAMUD_DISTRIB_COMMIT}/latest.zip" -o /tmp/dalamud.zip \
    && echo "${DALAMUD_DISTRIB_SHA256}  /tmp/dalamud.zip" | sha256sum -c - \
    && unzip -q /tmp/dalamud.zip -d /opt/dalamud \
    && rm /tmp/dalamud.zip

ENV DALAMUD_HOME=/opt/dalamud \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    NUGET_PACKAGES=/root/.nuget/packages

WORKDIR /src
