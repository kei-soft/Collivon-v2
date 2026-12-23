FROM centaur-agent:latest
USER root
ARG CODEX_VERSION=0.179.0
RUN npm install --global --no-fund --no-audit --ignore-scripts "@openai/codex@${CODEX_VERSION}" \
    && codex --version | grep -F "codex-cli ${CODEX_VERSION}" \
    && npm cache clean --force
USER agent
RUN codex --version && command -v harness-server && command -v claude
