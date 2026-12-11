FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build

RUN git clone --depth=1 https://github.com/Ekwav/websocket-sharp \
    && git init dev && git -C dev remote add origin https://github.com/Coflnet/HypixelSkyblock.git && git -C dev fetch --depth=1 origin 2f1cc70446ad525ed13f6f6259a2528c60b8f36d && git -C dev checkout --detach FETCH_HEAD \
    && git clone --depth=1 https://github.com/Coflnet/SkyFilter.git \
    && git clone --depth=1 https://github.com/Coflnet/SkyBackendForFrontend.git
ARG SHARED_GOALS_REVISION=c28f3fcce3d48de12effb0531350cc8304437028
RUN git -C /build/SkyBackendForFrontend fetch --depth=1 origin "$SHARED_GOALS_REVISION" \
    && git -C /build/SkyBackendForFrontend checkout --detach FETCH_HEAD
WORKDIR /build/sky
COPY SkyModCommands.csproj SkyModCommands.csproj
RUN dotnet restore --disable-build-servers
COPY . .
RUN rm -f SkyModCommands.sln && dotnet test --disable-build-servers
RUN dotnet publish -c release -o /app --disable-build-servers

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app

COPY --from=build /app .

ENV ASPNETCORE_URLS=http://+:8000

USER $APP_UID

ENTRYPOINT ["dotnet", "SkyModCommands.dll", "--hostBuilder:reloadConfigOnChange=false"]
