# ==============================================================================
# Dockerfile для сервиса Gateway (C-02)
# ==============================================================================

# ------------------------------------------------------------------------------
# STAGE 1: Сборка (Build)
# ------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Копируем только .csproj для кэширования слоя восстановления NuGet
COPY ["Gateway.csproj", "./"]

RUN dotnet restore "Gateway.csproj"

# Копируем весь остальной исходный код
COPY . .

# Собираем в Release и публикуем
RUN dotnet publish "Gateway.csproj" -c Release -o /app/publish --no-restore

# ------------------------------------------------------------------------------
# STAGE 2: Запуск (Runtime)
# ------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:8.0-alpine@sha256:862a092806bace0c5219879fdbc42da770ac4975a35499ecadc9ede79a21d244 AS runtime
RUN apk upgrade --no-cache && apk add --no-cache icu-libs icu-data-full tzdata
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
WORKDIR /app

COPY --from=build /app/publish .

# Gateway — единственный сервис, который будет смотреть наружу (порт 8080)
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

USER app
ENTRYPOINT ["dotnet", "Gateway.dll"]