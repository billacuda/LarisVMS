#!/bin/sh
# LarisVMS: before install or upgrade (deb preinst, rpm %pre). Creates the larisvms service account
# the Web server, node, and proxy run as. It's shared by all three and kept on removal, like the data.
set -e

if ! getent group larisvms >/dev/null 2>&1; then
    groupadd --system larisvms
fi
if ! getent passwd larisvms >/dev/null 2>&1; then
    nologin=/usr/sbin/nologin
    [ -x "$nologin" ] || nologin=/sbin/nologin
    useradd --system --gid larisvms --home-dir /var/lib/larisvms --no-create-home \
        --shell "$nologin" --comment "LarisVMS services" larisvms
fi

# GPU devices (VAAPI, OpenVINO, CUDA) are group-owned by video or render; the node needs them. So are
# the AI accelerator modules: an Intel NPU (render), a Coral USB (plugdev, by this package's udev
# rule), a Coral PCIe (apex, from gasket-dkms) and a Hailo (hailo, when its driver creates one).
for group in video render plugdev apex hailo; do
    if getent group "$group" >/dev/null 2>&1; then
        usermod -a -G "$group" larisvms
    fi
done

exit 0
