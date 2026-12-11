# syntax=docker/dockerfile:1.7

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore only what the API needs. Directory.Build.props applies from /src.
COPY Directory.Build.props ./
COPY src/FaceVerify.Core/FaceVerify.Core.csproj src/FaceVerify.Core/
COPY src/FaceVerify.Infrastructure/FaceVerify.Infrastructure.csproj src/FaceVerify.Infrastructure/
COPY src/FaceVerify.Api/FaceVerify.Api.csproj src/FaceVerify.Api/
RUN dotnet restore src/FaceVerify.Api/FaceVerify.Api.csproj

COPY src/ src/
RUN dotnet publish src/FaceVerify.Api/FaceVerify.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_TieredPGO=1 \
    DOTNET_gcServer=1 \
    DOTNET_EnableDiagnostics=0

# Runtime mounts (declared for documentation; mount them read-only in production):
#   /models                    GGUF model pack
#   /opt/facedetect            libfacedetect.so
#   /tmp/faceverify-engine     encrypted tmpfs/emptyDir for staging
RUN mkdir -p /models /opt/facedetect /tmp/faceverify-engine \
    && chown -R $APP_UID:$APP_UID /tmp/faceverify-engine

COPY --from=build /app/publish ./

USER $APP_UID
EXPOSE 8080

ENTRYPOINT ["dotnet", "FaceVerify.Api.dll"]
