ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0.403-noble@sha256:212fe4cb74627d5adf9817a4088906ae3edff1bd853bb27565d4b46731efe61e
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0.15-noble@sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e
FROM ${DOTNET_SDK_IMAGE} AS build
WORKDIR /build
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY docs/contracts/module-manifest.schema.json docs/contracts/
COPY src/Platform.Infrastructure/ src/Platform.Infrastructure/
COPY src/Platform.InstallationWorker/ src/Platform.InstallationWorker/
RUN dotnet restore src/Platform.InstallationWorker/Platform.InstallationWorker.csproj --locked-mode
RUN dotnet publish src/Platform.InstallationWorker/Platform.InstallationWorker.csproj -c Release --no-restore -o /publish/worker
FROM ${DOTNET_RUNTIME_IMAGE} AS runtime
WORKDIR /app
COPY --from=build /publish/worker/ ./
ENV DOTNET_EnableDiagnostics=0
USER 10001:10001
ENTRYPOINT ["dotnet", "Platform.InstallationWorker.dll"]
