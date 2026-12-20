# Pass the compiled SPA as the named BuildKit context "www".
FROM nginx:stable-alpine
ARG WEB_ROOT=/
COPY --from=www ${WEB_ROOT} /srv/ui/
COPY nginx.conf /etc/nginx/nginx.conf
USER 101
ENTRYPOINT ["nginx", "-g", "daemon off;"]
