FROM postgres:16-alpine@sha256:f2f98726820d0342055351c6e9d36e705f5bfffb3dd53ff556325114b08afb6d

# Use Alpine's privilege-drop helper when the upstream entrypoint starts as root.
RUN apk upgrade --no-cache \
    && apk add --no-cache su-exec \
    && grep -q 'exec gosu postgres ' /usr/local/bin/docker-entrypoint.sh \
    && sed -i 's/exec gosu postgres /exec su-exec postgres /' /usr/local/bin/docker-entrypoint.sh \
    && rm /usr/local/bin/gosu
