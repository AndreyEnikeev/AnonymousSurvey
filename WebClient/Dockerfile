FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY services/SecureChannel/SecureChannel.csproj services/SecureChannel/
COPY WebClient/WebClient.csproj WebClient/
RUN dotnet restore "WebClient/WebClient.csproj"
COPY services/SecureChannel/ services/SecureChannel/
COPY WebClient/ WebClient/
RUN dotnet publish "WebClient/WebClient.csproj" -c Release -o /app/publish --no-restore
FROM mcr.microsoft.com/dotnet/aspnet:8.0-alpine@sha256:862a092806bace0c5219879fdbc42da770ac4975a35499ecadc9ede79a21d244 AS runtime
RUN apk upgrade --no-cache && apk add --no-cache icu-libs icu-data-full tzdata
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

USER app
ENTRYPOINT ["dotnet", "WebClient.dll"]