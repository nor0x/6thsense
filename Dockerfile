# Hosted multi-user SixthSense (`sixthsense host`). All state lives in the /data volume.
# Works with Podman and Docker (image names are fully qualified for Podman's short-name policy):
#   podman build -t sixthsense .
#   podman run -p 8080:8080 -v sixthsense-data:/data --env-file .env sixthsense

FROM --platform=$BUILDPLATFORM docker.io/library/node:22-alpine AS web
WORKDIR /web
COPY src/app/sixthsense/package.json src/app/sixthsense/package-lock.json ./
RUN npm ci
COPY src/app/sixthsense/ ./
RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY src/core/SixthSense.Core/SixthSense.Core.csproj src/core/SixthSense.Core/
COPY src/api/SixthSense.csproj src/api/
RUN dotnet restore src/api/SixthSense.csproj -a $TARGETARCH -p:SelfContained=false -p:PublishSingleFile=false
COPY src/ src/
COPY --from=web /web/dist src/app/sixthsense/dist
# Framework-dependent (the runtime image provides ASP.NET Core); the SPA was built in the web stage.
RUN dotnet publish src/api/SixthSense.csproj -c Release -a $TARGETARCH --no-restore \
    -p:SelfContained=false -p:PublishSingleFile=false -p:SkipSpa=true -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# The commit this image was built from; /healthz returns it as X-Revision. Empty unless passed with --build-arg.
ARG SOURCE_REVISION=
WORKDIR /app
COPY --from=build /app .
ENV SIXTHSENSE_Revision=$SOURCE_REVISION \
    ASPNETCORE_HTTP_PORTS=8080 \
    SIXTHSENSE_Storage__Root=/data/users \
    SIXTHSENSE_Hosted__UsersFile=/data/users.db \
    SIXTHSENSE_Hosted__KeysDir=/data/keys \
    SIXTHSENSE_Hosted__DownloadsDir=/data/downloads \
    SIXTHSENSE_Hosted__TrustProxy=true
RUN mkdir -p /data && chown $APP_UID /data
VOLUME /data
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "sixthsense.dll", "host"]
