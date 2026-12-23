FROM node:22-bookworm-slim
RUN apt-get update && apt-get install -y --no-install-recommends git ca-certificates ripgrep && rm -rf /var/lib/apt/lists/*
RUN npm install -g @openai/codex@0.178.0 @anthropic-ai/claude-code@2.1.351
USER 65534:65534
WORKDIR /work
