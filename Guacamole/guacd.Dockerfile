FROM guacamole/guacd:1.5.5

# Ensure guacd has a writable home directory for FreeRDP TLS certs and NLA caches,
# and install Kerberos libraries needed by FreeRDP GSSAPI/NLA authentication.
USER root
RUN mkdir -p /home/guacd && \
    chown daemon:daemon /home/guacd && \
    sed -i 's|daemon:x:2:2:daemon:/sbin:/sbin/nologin|daemon:x:2:2:daemon:/home/guacd:/sbin/nologin|' /etc/passwd && \
    apk add --no-cache krb5-libs

USER daemon
