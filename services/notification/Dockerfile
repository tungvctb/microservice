# syntax=docker/dockerfile:1
# Build context là thư mục gốc repo vì service tham chiếu tới shared/BuildingBlocks.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build

# 7 service build song song -> mỗi MSBuild tự spawn nhiều node, rất dễ làm buildkit bị OOM-kill.
# Khoá về 1 node, tắt node reuse / build server để giữ RAM ở mức dự đoán được.
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 MSBUILDDISABLENODEREUSE=1
WORKDIR /src

# Copy trước file build props + csproj để tận dụng cache layer khi chỉ đổi code.
COPY Directory.Build.props Directory.Packages.props ./
COPY shared/ shared/
COPY services/notification/src/ services/notification/src/

RUN dotnet restore services/notification/src/Notification.Api/Notification.Api.csproj /m:1 --nologo
RUN dotnet publish services/notification/src/Notification.Api/Notification.Api.csproj \
    -c Release -o /app/publish --no-restore /p:UseAppHost=false /m:1

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# Chạy bằng user không phải root.
RUN adduser --disabled-password --gecos "" --uid 5678 appuser && chown -R appuser /app
USER appuser

COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=1

EXPOSE 8080
ENTRYPOINT ["dotnet", "Notification.Api.dll"]
