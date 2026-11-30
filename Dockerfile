FROM hub.aiursoft.com/aiursoft/internalimages/dotnet

ARG NUGET_SOURCE=https://api.nuget.org/v3/index.json

RUN apt update && apt install -y git unzip wget cron && rm -rf /var/lib/apt/lists/*
RUN mkdir -p /root/.local/share/NugetNinjaWorkspace/
RUN mkdir -p /root/.dotnet/tools

WORKDIR /app
COPY . .
RUN dotnet restore *.sln --source "$NUGET_SOURCE" && \
    dotnet build -maxcpucount:1 --configuration Release --no-restore --no-self-contained *.sln && \
    dotnet pack -maxcpucount:1 --configuration Release --no-restore --no-build *.sln

RUN dotnet tool install --global Aiursoft.NugetNinja          --source /app/src/Aiursoft.NugetNinja/bin/Release/ && \
    dotnet tool install --global Aiursoft.NugetNinja.PrBot    --source /app/src/Aiursoft.NugetNinja.PrBot/bin/Release/ && \
    dotnet tool install --global Aiursoft.NugetNinja.MergeBot --source /app/src/Aiursoft.NugetNinja.MergeBot/bin/Release/
     
RUN /root/.dotnet/tools/ninja --version

# Both bots mutate the shared workspace and must not overlap, including manual runs.
RUN command -v flock && chmod +x /app/docker/run-bot.sh
RUN printf '%s\n' '#!/bin/sh' \
    'exec /app/docker/run-bot.sh pr /root/.dotnet/tools/ninja-bot "$@"' \
    > /start.sh && chmod +x /start.sh
RUN printf '%s\n' '#!/bin/sh' \
    'exec /app/docker/run-bot.sh merge /root/.dotnet/tools/ninja-merge-bot "$@"' \
    > /start-merge.sh && chmod +x /start-merge.sh

ENV PATH="/root/.dotnet/tools:${PATH}"
ENV DOTNET_RUNNING_IN_CONTAINER=true

# Register a crontab job to run ninja-bot every day
RUN crontab -l | { cat; echo "0 5 * * * /start.sh       > /var/log/ninja-bot.log 2>&1";       } | crontab -

# Register multiple auto merge jobs, because some CI may run very slow.
RUN crontab -l | { cat; echo "0 6 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 7 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 8 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -

# Register a crontab job to run ninja-bot every day
RUN crontab -l | { cat; echo "0 11 * * * /start.sh       > /var/log/ninja-bot.log 2>&1";       } | crontab -

# Register multiple auto merge jobs, because some CI may run very slow.
RUN crontab -l | { cat; echo "0 12 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 13 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 14 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -

# Register a crontab job to run ninja-bot every day
RUN crontab -l | { cat; echo "0 17 * * * /start.sh       > /var/log/ninja-bot.log 2>&1";       } | crontab -

# Register multiple auto merge jobs, because some CI may run very slow.
RUN crontab -l | { cat; echo "0 18 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 19 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 20 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -

# Register a crontab job to run ninja-bot every day
RUN crontab -l | { cat; echo "0 23 * * * /start.sh       > /var/log/ninja-bot.log 2>&1";       } | crontab -

# Register multiple auto merge jobs, because some CI may run very slow.
RUN crontab -l | { cat; echo "0 0 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 1 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -
RUN crontab -l | { cat; echo "0 2 * * * /start-merge.sh > /var/log/ninja-merge-bot.log 2>&1"; } | crontab -

VOLUME /root/.local/share/NugetNinjaWorkspace/

# Run this job at the beginning with verbose output

ENTRYPOINT ["sh", "-c", "printenv | grep -v \"NO_PROXY\" >> /etc/environment && cron -f -L 15"]
