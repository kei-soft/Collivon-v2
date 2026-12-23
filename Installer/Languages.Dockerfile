FROM alpine:3.22
RUN apk add --no-cache openjdk21-jdk go rust cargo g++ nodejs npm \
    && npm install --global --ignore-scripts --no-fund --no-audit typescript@5.9.3 \
    && npm cache clean --force \
    && javac -version && go version && cargo --version && g++ --version && tsc --version
ENV GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local GOCACHE=/work/.gocache CARGO_NET_OFFLINE=true
