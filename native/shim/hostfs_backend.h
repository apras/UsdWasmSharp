// HostFs backend hook (Route C experiment): when the guest
// environment requests it, usd_init mounts the WASMFS HostFs backend
// at "/data" instead of mirroring the WASI preopen into WASMFS
// memory. Returns true when the mount happened (a preopen was
// present and the mount succeeded); false leaves the caller on the
// classic mirror path. See hostfs_backend.cpp for the design notes.
#pragma once

bool usd_hostfs_mount_data();
