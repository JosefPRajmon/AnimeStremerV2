FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY AnimePlayerV2.csproj .
RUN dotnet restore AnimePlayerV2.csproj
COPY . .
RUN dotnet publish AnimePlayerV2.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source=https://github.com/JosefPRajmon/AnimeStremerV2
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
RUN mkdir -p /data /media && chown -R $APP_UID /data /media
ENV Database__Provider=Sqlite \
    ConnectionStrings__DefaultConnection="Data Source=/data/anime.db" \
    DataProtection__KeysPath=/data/keys \
    Media__RootPath=/media \
    Library__RootPath=/library
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "AnimePlayerV2.dll"]
