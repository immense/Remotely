ARG REMOTELY_BASE
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS desktop
WORKDIR /src
COPY Directory.Build.props ./
COPY Shared/ Shared/
COPY Desktop.Native/ Desktop.Native/
COPY Desktop.Shared/ Desktop.Shared/
COPY Desktop.UI/ Desktop.UI/
COPY Desktop.Linux/ Desktop.Linux/
RUN dotnet publish Desktop.Linux/Desktop.Linux.csproj -c Release -r linux-x64 --self-contained true \
    -p:PublishProfile=desktop-linux-x64 -o /out/quick --source https://api.nuget.org/v3/index.json \
    && test -x /out/quick/Remotely_Desktop

FROM desktop AS agent
RUN apt-get update && apt-get install -y --no-install-recommends zip unzip && rm -rf /var/lib/apt/lists/*
COPY Agent/ Agent/
RUN dotnet publish Agent/Agent.csproj -c Release -r linux-x64 --self-contained true \
    -o /out/agent --source https://api.nuget.org/v3/index.json \
    && dotnet publish Desktop.Linux/Desktop.Linux.csproj -c Release -r linux-x64 --self-contained true \
    -p:PublishProfile=packaged-linux-x64 -o /out/agent/Desktop --source https://api.nuget.org/v3/index.json \
    && cd /out/agent && test -x Remotely_Agent && test -x Desktop/Remotely_Desktop \
    && zip -q -r /out/Remotely-Linux.zip . && unzip -tq /out/Remotely-Linux.zip

FROM ${REMOTELY_BASE} AS pilot
COPY --from=desktop /out/quick/Remotely_Desktop /app/wwwroot/Content/Linux-x64/Remotely_Desktop

FROM pilot AS rollout
COPY --from=agent /out/Remotely-Linux.zip /app/wwwroot/Content/Remotely-Linux.zip
COPY Server/wwwroot/Content/Install-Ubuntu-x64.sh Server/wwwroot/Content/Install-Manjaro-x64.sh /app/wwwroot/Content/
