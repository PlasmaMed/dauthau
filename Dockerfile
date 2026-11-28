FROM node:22-bookworm-slim AS web
WORKDIR /src/Dauthau_web
COPY Dauthau_web/package*.json ./
RUN npm ci
COPY Dauthau_web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY dauthau_api/DauThau.Api.csproj dauthau_api/
RUN dotnet restore dauthau_api/DauThau.Api.csproj
COPY dauthau_api/ dauthau_api/
RUN dotnet publish dauthau_api/DauThau.Api.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0-bookworm-slim
RUN apt-get update && apt-get install -y --no-install-recommends poppler-utils tesseract-ocr tesseract-ocr-vie tesseract-ocr-eng \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir /keys && chown app:app /keys
WORKDIR /app
COPY --from=build /out/ ./
COPY --from=web /src/Dauthau_web/dist/ ./wwwroot/
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "DauThau.Api.dll"]

