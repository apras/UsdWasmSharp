// ---------------------------------------------------------------- HostFs
// Route C (mirror elimination), experimental and opt-in: a WASMFS
// custom backend that serves the guest "/data" tree DIRECTLY from
// the WASI preopen (fd 3) instead of copying the whole tree into
// WASMFS memory at usd_init (mirrorPreopen in shim_runtime.cpp).
//
// Why: WASMFS has no WASI backend and never sees the preopen (its
// root is a MemoryBackend), so the mirror exists only to make host
// files visible to stdio-based USD file access. The mirror costs the
// tree's total size in linear memory before any stage opens; with
// the 4 GiB ceiling (Route A) a ~3.1 GiB tree leaves <1 GiB of
// working room. This backend removes the mirror copy: file content
// is read/written on demand through raw WASI calls (path_open /
// fd_pread / fd_pwrite / fd_readdir / ...), the same primitives the
// mirror itself is built from. Only files a stage actually opens
// occupy guest memory, and only in the form USD itself materializes.
//
// Design follows Emscripten's Node backend (the reference custom
// backend): each File object carries its path relative to the
// preopen root, opens map to a single refcounted host fd per File,
// and the directory dcache (maintainsFileIdentity() == false)
// keeps File identity. Known inherited limitation, same as Node:
// renaming a directory leaves the stored relative paths of its
// already-materialized descendants stale.
//
// WASI errnos are NOT POSIX errnos (e.g. NOENT is 44, not 2); the
// backend API returns negative POSIX errnos, so every raw result is
// mapped through wasiErr() below.
//
// Scope notes for the experiment: modes are synthesized (0666
// files / 0777 dirs) because WASI filestat carries no permission
// bits, and timestamps are the File object's creation times, as
// with the memory backend. Writes go straight to the host, so
// usd_sync_data has nothing to write back in this mode.

#include <cstdint>
#include <cstring>
#include <fcntl.h>
#include <memory>
#include <string>
#include <sys/stat.h>
#include <utility>
#include <vector>
#include <wasi/api.h>

#define RAW_WASI(name) __attribute__((import_module("wasi_snapshot_preview1"), import_name(name)))
extern "C" {
RAW_WASI("path_open") __wasi_errno_t raw_path_open(__wasi_fd_t, __wasi_lookupflags_t, const char*, size_t, __wasi_oflags_t, __wasi_rights_t, __wasi_rights_t, __wasi_fdflags_t, __wasi_fd_t*);
RAW_WASI("fd_close") __wasi_errno_t raw_fd_close(__wasi_fd_t);
RAW_WASI("fd_readdir") __wasi_errno_t raw_fd_readdir(__wasi_fd_t, void*, __wasi_size_t, __wasi_dircookie_t, __wasi_size_t*);
RAW_WASI("fd_pread") __wasi_errno_t raw_fd_pread(__wasi_fd_t, const __wasi_iovec_t*, size_t, __wasi_filesize_t, __wasi_size_t*);
RAW_WASI("fd_pwrite") __wasi_errno_t raw_fd_pwrite(__wasi_fd_t, const __wasi_ciovec_t*, size_t, __wasi_filesize_t, __wasi_size_t*);
RAW_WASI("fd_sync") __wasi_errno_t raw_fd_sync(__wasi_fd_t);
RAW_WASI("fd_filestat_get") __wasi_errno_t raw_fd_filestat_get(__wasi_fd_t, __wasi_filestat_t*);
RAW_WASI("fd_filestat_set_size") __wasi_errno_t raw_fd_filestat_set_size(__wasi_fd_t, __wasi_filesize_t);
RAW_WASI("path_filestat_get") __wasi_errno_t raw_path_filestat_get(__wasi_fd_t, __wasi_lookupflags_t, const char*, size_t, __wasi_filestat_t*);
RAW_WASI("path_create_directory") __wasi_errno_t raw_path_create_directory(__wasi_fd_t, const char*, size_t);
RAW_WASI("path_unlink_file") __wasi_errno_t raw_path_unlink_file(__wasi_fd_t, const char*, size_t);
RAW_WASI("path_remove_directory") __wasi_errno_t raw_path_remove_directory(__wasi_fd_t, const char*, size_t);
RAW_WASI("path_rename") __wasi_errno_t raw_path_rename(__wasi_fd_t, const char*, size_t, __wasi_fd_t, const char*, size_t);
RAW_WASI("path_symlink") __wasi_errno_t raw_path_symlink(const char*, size_t, __wasi_fd_t, const char*, size_t);
RAW_WASI("path_readlink") __wasi_errno_t raw_path_readlink(__wasi_fd_t, const char*, size_t, uint8_t*, __wasi_size_t, __wasi_size_t*);
}

#include "backend.h"
#include "file.h"
#include "wasmfs.h"

// The public <emscripten/wasmfs.h> spells the backend handle as an
// opaque global struct Backend*, while the internal headers use
// wasmfs::backend_t for the same pointer; including both makes the
// name ambiguous. Declare the one entry point used here with the
// internal type (C linkage: the symbol is the same).
extern "C" int wasmfs_create_directory(const char* path, mode_t mode,
                                       wasmfs::backend_t backend);

#include "hostfs_backend.h"

namespace {

// Map a WASI errno to a negative POSIX errno for the backend API.
int wasiErr(__wasi_errno_t e) {
    switch (e) {
        case __WASI_ERRNO_SUCCESS: return 0;
        case __WASI_ERRNO_ACCES: return -EACCES;
        case __WASI_ERRNO_AGAIN: return -EAGAIN;
        case __WASI_ERRNO_BADF: return -EBADF;
        case __WASI_ERRNO_BUSY: return -EBUSY;
        case __WASI_ERRNO_EXIST: return -EEXIST;
        case __WASI_ERRNO_FAULT: return -EFAULT;
        case __WASI_ERRNO_FBIG: return -EFBIG;
        case __WASI_ERRNO_INTR: return -EINTR;
        case __WASI_ERRNO_INVAL: return -EINVAL;
        case __WASI_ERRNO_IO: return -EIO;
        case __WASI_ERRNO_ISDIR: return -EISDIR;
        case __WASI_ERRNO_LOOP: return -ELOOP;
        case __WASI_ERRNO_MLINK: return -EMLINK;
        case __WASI_ERRNO_NAMETOOLONG: return -ENAMETOOLONG;
        case __WASI_ERRNO_NFILE: return -ENFILE;
        case __WASI_ERRNO_MFILE: return -EMFILE;
        case __WASI_ERRNO_NOENT: return -ENOENT;
        case __WASI_ERRNO_NOMEM: return -ENOMEM;
        case __WASI_ERRNO_NOSPC: return -ENOSPC;
        case __WASI_ERRNO_NOTDIR: return -ENOTDIR;
        case __WASI_ERRNO_NOTEMPTY: return -ENOTEMPTY;
        case __WASI_ERRNO_NOTSUP: return -ENOTSUP;
        case __WASI_ERRNO_PERM: return -EPERM;
        case __WASI_ERRNO_PIPE: return -EPIPE;
        case __WASI_ERRNO_RANGE: return -ERANGE;
        case __WASI_ERRNO_SPIPE: return -ESPIPE;
        case __WASI_ERRNO_XDEV: return -EXDEV;
        case __WASI_ERRNO_NOTCAPABLE: return -EPERM;
        default: return -EIO;
    }
}

using namespace wasmfs;

// Per-file host state: the path relative to the preopen root plus a
// single lazily opened host fd shared by all WASMFS opens of this
// File (the Node backend's NodeState pattern).
struct HostState {
    std::string rel;  // "" = the preopen root itself
    size_t openCount = 0;
    oflags_t openFlags = 0;
    __wasi_fd_t fd = 0;
    bool fdOpen = false;

    explicit HostState(std::string r) : rel(std::move(r)) {}
    bool isOpen() const { return openCount > 0; }
    bool isWritable() const {
        return openFlags == O_WRONLY || openFlags == O_RDWR;
    }

    int open(oflags_t flags) {
        if (openCount > 0) {
            bool haveWrite = isWritable();
            bool wantWrite = flags == O_WRONLY || flags == O_RDWR;
            bool haveRead = openFlags == O_RDONLY || openFlags == O_RDWR;
            bool wantRead = flags == O_RDONLY || flags == O_RDWR;
            if ((wantWrite && !haveWrite) || (wantRead && !haveRead)) {
                // Reopen with the union of the access modes.
                oflags_t merged = (haveRead || wantRead) &&
                                          (haveWrite || wantWrite)
                                      ? O_RDWR
                                      : flags;
                __wasi_fd_t fresh = 0;
                int err = openRaw(merged, &fresh);
                if (err) return err;
                raw_fd_close(fd);
                fd = fresh;
                openFlags = merged;
            }
            ++openCount;
            return 0;
        }
        __wasi_fd_t fresh = 0;
        int err = openRaw(flags, &fresh);
        if (err) return err;
        fd = fresh;
        fdOpen = true;
        openFlags = flags;
        openCount = 1;
        return 0;
    }

    int close() {
        if (--openCount == 0 && fdOpen) {
            __wasi_errno_t e = raw_fd_close(fd);
            fdOpen = false;
            fd = 0;
            return wasiErr(e);
        }
        return 0;
    }

private:
    int openRaw(oflags_t flags, __wasi_fd_t* out) {
        __wasi_rights_t rights = 0;
        if (flags == O_RDONLY || flags == O_RDWR)
            rights |= __WASI_RIGHTS_FD_READ;
        if (flags == O_WRONLY || flags == O_RDWR)
            rights |= __WASI_RIGHTS_FD_WRITE;
        __wasi_errno_t e = raw_path_open(
            3, 0, rel.c_str(), rel.size(), 0, rights, rights, 0, out);
        return wasiErr(e);
    }
};

class HostFile : public DataFile {
public:
    HostState state;

    HostFile(mode_t mode, backend_t backend, std::string rel)
        : DataFile(mode, backend), state(std::move(rel)) {}

private:
    off_t getSize() override {
        __wasi_filestat_t fst;
        __wasi_errno_t e;
        if (state.isOpen()) {
            e = raw_fd_filestat_get(state.fd, &fst);
        } else {
            e = raw_path_filestat_get(3, 0, state.rel.c_str(),
                                      state.rel.size(), &fst);
        }
        if (e) return wasiErr(e);
        return (off_t)fst.size;
    }

    int setSize(off_t size) override {
        if (state.isOpen() && state.isWritable())
            return wasiErr(
                raw_fd_filestat_set_size(state.fd, (__wasi_filesize_t)size));
        // There is no path_filestat_set_size in the host's WASI
        // (Wasmtime does not define that import, and the module
        // must only import what the host defines): resize through
        // a transient read-write open instead.
        __wasi_fd_t fd = 0;
        __wasi_rights_t rights =
            __WASI_RIGHTS_FD_READ | __WASI_RIGHTS_FD_WRITE;
        __wasi_errno_t e = raw_path_open(3, 0, state.rel.c_str(),
                                         state.rel.size(), 0, rights,
                                         rights, 0, &fd);
        if (e) return wasiErr(e);
        e = raw_fd_filestat_set_size(fd, (__wasi_filesize_t)size);
        raw_fd_close(fd);
        return wasiErr(e);
    }

    int open(oflags_t flags) override { return state.open(flags); }
    int close() override { return state.close(); }

    // The host's fd_pread/fd_pwrite move at most 64 KiB per call
    // (observed with Wasmtime: a 184,951-byte pread returned
    // 65,536), while WASMFS DataFile semantics — and readers above
    // it, which may do a single read() for a whole file — expect
    // read()/write() to transfer as much as possible, like the
    // memory backend's memcpy. Loop until the request is satisfied
    // or the host reports EOF / an error.
    ssize_t read(uint8_t* buf, size_t len, off_t offset) override {
        size_t done = 0;
        while (done < len) {
            __wasi_iovec_t iov{buf + done, len - done};
            __wasi_size_t n = 0;
            __wasi_errno_t e = raw_fd_pread(
                state.fd, &iov, 1,
                (__wasi_filesize_t)(offset + (off_t)done), &n);
            if (e) return done ? (ssize_t)done : wasiErr(e);
            if (n == 0) break;  // EOF
            done += n;
        }
        return (ssize_t)done;
    }

    ssize_t write(const uint8_t* buf, size_t len, off_t offset) override {
        size_t done = 0;
        while (done < len) {
            __wasi_ciovec_t iov{buf + done, len - done};
            __wasi_size_t n = 0;
            __wasi_errno_t e = raw_fd_pwrite(
                state.fd, &iov, 1,
                (__wasi_filesize_t)(offset + (off_t)done), &n);
            if (e) return done ? (ssize_t)done : wasiErr(e);
            if (n == 0) return -EIO;  // no progress possible
            done += n;
        }
        return (ssize_t)done;
    }

    int flush() override {
        if (!state.isOpen()) return 0;
        return wasiErr(raw_fd_sync(state.fd));
    }
};

class HostSymlink : public Symlink {
public:
    std::string rel;
    std::string fixedTarget;  // set only for backend-created symlinks

    HostSymlink(backend_t backend, std::string relPath)
        : Symlink(backend), rel(std::move(relPath)) {}

    std::string getTarget() const override {
        if (!fixedTarget.empty()) return fixedTarget;
        std::vector<uint8_t> buf(4096);
        __wasi_size_t used = 0;
        if (raw_path_readlink(3, rel.c_str(), rel.size(), buf.data(),
                              buf.size(), &used) != 0)
            return "";
        return std::string((const char*)buf.data(), used);
    }
};

class HostDirectory : public Directory {
public:
    HostState state;

    HostDirectory(mode_t mode, backend_t backend, std::string rel)
        : Directory(mode, backend), state(std::move(rel)) {}

private:
    std::string childRel(const std::string& name) const {
        return state.rel.empty() ? name : state.rel + "/" + name;
    }

    std::shared_ptr<File> getChild(const std::string& name) override {
        std::string rel = childRel(name);
        __wasi_filestat_t fst;
        // Lookupflags 0: stat the link itself, so symlinks stay
        // symlinks (the mirror tree has the same view of the data).
        if (raw_path_filestat_get(3, 0, rel.c_str(), rel.size(), &fst) != 0)
            return nullptr;
        switch (fst.filetype) {
            case __WASI_FILETYPE_REGULAR_FILE:
                return std::make_shared<HostFile>(0666, getBackend(), rel);
            case __WASI_FILETYPE_DIRECTORY:
                return std::make_shared<HostDirectory>(0777, getBackend(),
                                                       rel);
            case __WASI_FILETYPE_SYMBOLIC_LINK:
                return std::make_shared<HostSymlink>(getBackend(), rel);
            default:
                return nullptr;
        }
    }

    std::shared_ptr<DataFile> insertDataFile(const std::string& name,
                                             mode_t mode) override {
        std::string rel = childRel(name);
        __wasi_fd_t fd = 0;
        __wasi_rights_t rights =
            __WASI_RIGHTS_FD_READ | __WASI_RIGHTS_FD_WRITE;
        if (raw_path_open(3, 0, rel.c_str(), rel.size(),
                          __WASI_OFLAGS_CREAT, rights, rights, 0, &fd) != 0)
            return nullptr;
        raw_fd_close(fd);
        return std::make_shared<HostFile>(mode, getBackend(), rel);
    }

    std::shared_ptr<Directory> insertDirectory(const std::string& name,
                                               mode_t mode) override {
        std::string rel = childRel(name);
        if (raw_path_create_directory(3, rel.c_str(), rel.size()) != 0)
            return nullptr;
        return std::make_shared<HostDirectory>(mode, getBackend(), rel);
    }

    std::shared_ptr<Symlink> insertSymlink(const std::string& name,
                                           const std::string& target) override {
        std::string rel = childRel(name);
        if (raw_path_symlink(target.c_str(), target.size(), 3, rel.c_str(),
                             rel.size()) != 0)
            return nullptr;
        return std::make_shared<HostSymlink>(getBackend(), rel);
    }

    int insertMove(const std::string& name,
                   std::shared_ptr<File> file) override {
        std::string from;
        if (auto f = std::dynamic_pointer_cast<HostFile>(file))
            from = f->state.rel;
        else if (auto d = std::dynamic_pointer_cast<HostDirectory>(file))
            from = d->state.rel;
        else if (auto s = std::dynamic_pointer_cast<HostSymlink>(file))
            from = s->rel;
        else
            return -EXDEV;
        std::string to = childRel(name);
        return wasiErr(raw_path_rename(3, from.c_str(), from.size(), 3,
                                       to.c_str(), to.size()));
    }

    int removeChild(const std::string& name) override {
        std::string rel = childRel(name);
        __wasi_errno_t e = raw_path_unlink_file(3, rel.c_str(), rel.size());
        if (e == __WASI_ERRNO_ISDIR)
            e = raw_path_remove_directory(3, rel.c_str(), rel.size());
        return wasiErr(e);
    }

    ssize_t getNumEntries() override {
        auto entries = getEntries();
        if (int err = entries.getError()) return err;
        return (ssize_t)entries->size();
    }

    MaybeEntries getEntries() override {
        // The root lists fd 3 itself; other directories are opened
        // by relative path and closed afterwards.
        __wasi_fd_t dirFd = 3;
        bool closeFd = false;
        if (!state.rel.empty()) {
            __wasi_rights_t rights =
                __WASI_RIGHTS_FD_READ | __WASI_RIGHTS_PATH_OPEN;
            __wasi_errno_t e = raw_path_open(
                3, 0, state.rel.c_str(), state.rel.size(),
                __WASI_OFLAGS_DIRECTORY, rights, rights, 0, &dirFd);
            if (e) return {wasiErr(e)};
            closeFd = true;
        }
        std::vector<Entry> entries;
        int result = 0;
        std::vector<uint8_t> buf(8192);
        __wasi_dircookie_t cookie = 0;
        for (;;) {
            __wasi_size_t used = 0;
            __wasi_errno_t e =
                raw_fd_readdir(dirFd, buf.data(), buf.size(), cookie, &used);
            if (e) { result = wasiErr(e); break; }
            if (used == 0) break;
            size_t off = 0;
            bool truncated = false;
            while (off + sizeof(__wasi_dirent_t) <= used) {
                __wasi_dirent_t ent;
                memcpy(&ent, buf.data() + off, sizeof(ent));
                off += sizeof(ent);
                if (off + ent.d_namlen > used) { truncated = true; break; }
                std::string name((const char*)buf.data() + off, ent.d_namlen);
                off += ent.d_namlen;
                cookie = ent.d_next;
                if (name == "." || name == "..") continue;
                FileKind kind = File::UnknownKind;
                if (ent.d_type == __WASI_FILETYPE_DIRECTORY)
                    kind = File::DirectoryKind;
                else if (ent.d_type == __WASI_FILETYPE_REGULAR_FILE)
                    kind = File::DataFileKind;
                else if (ent.d_type == __WASI_FILETYPE_SYMBOLIC_LINK)
                    kind = File::SymlinkKind;
                else
                    continue;
                entries.push_back({name, kind, 0});
            }
            if (truncated || used < buf.size()) break;
        }
        if (closeFd) raw_fd_close(dirFd);
        if (result) return {result};
        return {entries};
    }
};

class HostBackend : public Backend {
public:
    std::shared_ptr<DataFile> createFile(mode_t mode) override {
        return std::make_shared<HostFile>(mode, this, "");
    }

    std::shared_ptr<Directory> createDirectory(mode_t mode) override {
        // The mount root: the preopen root itself.
        return std::make_shared<HostDirectory>(mode, this, "");
    }

    std::shared_ptr<Symlink> createSymlink(std::string target) override {
        auto link = std::make_shared<HostSymlink>(this, "");
        link->fixedTarget = target;
        return link;
    }
};

} // namespace

bool usd_hostfs_mount_data() {
    // Probe first, exactly like mirrorPreopen: readdir on fd 3 fails
    // when no preopen was configured, and then there is nothing to
    // serve (the caller stays on the mirror path, which no-ops too).
    uint8_t probe[64];
    __wasi_size_t used = 0;
    if (raw_fd_readdir(3, probe, sizeof(probe), 0, &used) != 0)
        return false;
    wasmfs::backend_t backend =
        wasmfs::wasmFS.addBackend(std::make_unique<HostBackend>());
    return wasmfs_create_directory("/data", 0777, backend) == 0;
}
