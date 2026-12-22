FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /source
COPY Directory.Build.props .
COPY src/ src/
RUN dotnet publish "src/Urgencias.${PROJECT}" -c Release -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /publish .
RUN mkdir -p /var/lib/urgencias-camas && chown "$APP_UID" /var/lib/urgencias-camas
USER $APP_UID
EXPOSE 8080
