# Web test chat client, dev and staging only (E03 5.11, BR-OPS-E01-20).
# Build context: repository root. Bases pinned by digest; tags kept for readability.
# Node.js exists in this build stage only.
FROM node:26-alpine@sha256:86e5f875d14818ce8131f24a3e8936c20694140045b8f03b645e60534852424e AS build
WORKDIR /src/testclient/web
COPY testclient/web/package.json testclient/web/package-lock.json ./
RUN npm ci --ignore-scripts --no-audit --no-fund
# The event schemas and the quick-pick questions are bundled into the page.
COPY contracts/events/ /src/contracts/events/
COPY eval/question-bank.json /src/eval/
COPY testclient/web/ ./
RUN npm run build

FROM nginxinc/nginx-unprivileged:stable-alpine@sha256:f5116ed4606f3eb015dd4a8e28cb9b351476dc0ad4bc6e9f93b19cec130cdf03
COPY testclient/docker/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /src/testclient/web/dist/ /usr/share/nginx/html/
EXPOSE 8080
