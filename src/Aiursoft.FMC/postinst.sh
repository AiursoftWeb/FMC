#!/bin/sh
set -e
mkdir -p /var/lib/aiursoft-fmc
chown www-data:www-data /var/lib/aiursoft-fmc

# Bootstrap config if missing (matching Docker entrypoint pattern)
if [ ! -f /etc/aiursoft-fmc/appsettings.json ]; then
    cp /usr/share/aiursoft-fmc/appsettings.json /etc/aiursoft-fmc/appsettings.json
fi
# Replace /usr/share copy with symlink to /etc
rm -f /usr/share/aiursoft-fmc/appsettings.json
ln -sf /etc/aiursoft-fmc/appsettings.json /usr/share/aiursoft-fmc/appsettings.json
