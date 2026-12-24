# Dockerfile for Glama MCP introspection.
#
# The revit-model-mcp server answers `initialize` + `tools/list` over stdio
# WITHOUT a live Revit connection — only tool *calls* need Revit, introspection
# does not. Glama builds this image, runs it, and reads the tool list to score
# the server. Build context is the repository root.
FROM python:3.15-slim@sha256:08a4c22c92b79ec821a7ad49768480039ee5b7accac3955228e75366e30abc8e

WORKDIR /app
COPY server/ /app/
RUN pip install --no-cache-dir --require-hashes -r requirements.docker.txt \
    && pip install --no-cache-dir --no-deps --editable .

# 'local' host is a no-op at startup (no connection is opened); it only matters
# when a tool is actually invoked, which Glama's introspection never does.
ENV REVIT_MCP_HOST=local

ENTRYPOINT ["revit-model-mcp"]
