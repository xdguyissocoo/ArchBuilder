#!/usr/bin/env python3
"""Host-side chroot broker for proot+qemu archiso builds.

Listens on 127.0.0.1:<ephemeral> and writes the port to
<OUTER_ROOT>/tmp/.proot-chroot.port so guest proot-exec clients can connect.

Protocol (all integers big-endian):
  Frame header: 1 byte type + 4 byte payload length + payload
  Client -> Broker:
    0x00 init: repeated length-prefixed strings/ints:
        root_dir (str), cwd (str), userspec (str), env_count (u32), env[k] (str),
        argc (u32), argv[k] (str)
    0x01 stdin data
    0x02 stdin EOF
  Broker -> Client:
    0x10 stdout data
    0x11 stderr data
    0x12 exit code (u32)
"""
import os
import shutil
import socket
import struct
import subprocess
import sys
import threading
import time

HOST_PREFIX = os.environ.get("HOST_PREFIX", "/data/user/0/ai.antigem/files/usr")
PROOT = os.environ.get("BROKER_PROOT", f"{HOST_PREFIX}/bin/proot")
QEMU = os.environ.get("BROKER_QEMU", f"{HOST_PREFIX}/bin/qemu-x86_64")
PROOT_LOADER = os.environ.get("BROKER_PROOT_LOADER", f"{HOST_PREFIX}/libexec/proot/loader")
OUTER_ROOT = os.path.realpath(os.environ["BROKER_ROOT"])
TMP_DIR = os.path.realpath(os.environ.get("BROKER_TMP") or os.environ.get("TMPDIR") or f"{HOST_PREFIX}/tmp")
os.makedirs(TMP_DIR, exist_ok=True)
# Bind host /data into inner root so bionic linker finds qemu's RUNPATH libs.
EXTRA_BINDS = os.environ.get("BROKER_EXTRA_BINDS", "/data").split(",")


class Reader:
    def __init__(self, data):
        self.data = data
        self.pos = 0

    def u32(self):
        v = struct.unpack_from(">I", self.data, self.pos)[0]
        self.pos += 4
        return v

    def s(self):
        n = self.u32()
        b = self.data[self.pos:self.pos + n]
        self.pos += n
        return b.decode("utf-8", "surrogateescape")


def recvn(conn, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = conn.recv(n - len(buf))
        if not chunk:
            return None
        buf.extend(chunk)
    return bytes(buf)


def read_frame(conn):
    hdr = recvn(conn, 5)
    if hdr is None:
        return None, None
    t = hdr[0]
    ln = struct.unpack(">I", hdr[1:])[0]
    payload = recvn(conn, ln) if ln else b""
    if payload is None:
        return None, None
    return t, payload


def handle(conn):
    sock_lock = threading.Lock()
    proc = None
    try:
        t, payload = read_frame(conn)
        if t != 0x00:
            return
        r = Reader(payload)
        root_dir = r.s()
        cwd = r.s()
        userspec = r.s()
        envc = r.u32()
        env_pairs = [r.s() for _ in range(envc)]
        argc = r.u32()
        argv = [r.s() for _ in range(argc)]

        # Resolve guest chroot dir (in current guest root namespace) to host dir.
        guest_prefix = ""
        for kv in env_pairs:
            if kv.startswith("PROOT_GUEST_PREFIX="):
                guest_prefix = kv.split("=", 1)[1]
        norm_prefix = os.path.normpath("/" + guest_prefix.strip("/"))
        if norm_prefix == "/":
            norm_prefix = ""
        norm_root = os.path.normpath("/" + root_dir.strip("/"))
        full_guest_root = norm_prefix + ("" if norm_root == "/" else norm_root)
        guest_root_clean = full_guest_root if full_guest_root else "/"

        if guest_root_clean == "/":
            host_root = OUTER_ROOT
        else:
            host_root = os.path.realpath(os.path.join(OUTER_ROOT, guest_root_clean.lstrip("/")))
        if host_root != OUTER_ROOT and not host_root.startswith(OUTER_ROOT + os.sep):
            raise RuntimeError(f"refusing chroot outside rootfs: {root_dir} -> {host_root}")
        if not os.path.isdir(host_root):
            raise RuntimeError(f"chroot dir not found: {host_root}")

        # Make sure mount points exist
        for d in ("dev", "proc", "sys", "dev/pts", "dev/shm", "tmp", "run"):
            os.makedirs(os.path.join(host_root, d), exist_ok=True)

        # Ensure resolv.conf exists (real file, not dangling symlink)
        resolv_src = os.path.join(OUTER_ROOT, "etc", "resolv.conf")
        resolv_dst = os.path.join(host_root, "etc", "resolv.conf")
        if os.path.isdir(os.path.dirname(resolv_dst)) and os.path.isfile(resolv_src):
            try:
                cur = open(resolv_dst, "rb").read() if os.path.isfile(resolv_dst) else b""
                src = open(resolv_src, "rb").read()
                if src and cur != src:
                    if os.path.lexists(resolv_dst):
                        os.remove(resolv_dst)
                    with open(resolv_dst, "wb") as f:
                        f.write(src)
            except OSError:
                pass

        # Inner proot env: inherit host-side essentials + guest env (minus bionic-breaking vars)
        inner_env = {}
        for kv in env_pairs:
            if "=" not in kv:
                continue
            k, v = kv.split("=", 1)
            if k in ("LD_LIBRARY_PATH", "LD_PRELOAD", "PROOT_TMP_DIR", "PROOT_LOADER",
                     "PROOT_NO_SECCOMP", "PROOT_CHROOT_PORT_FILE", "PROOT_CHROOT_CWD",
                     "PROOT_CHROOT_USERSPEC"):
                continue
            inner_env[k] = v
        inner_env["PROOT_GUEST_PREFIX"] = guest_root_clean if guest_root_clean != "/" else ""
        inner_env.setdefault("PATH", "/usr/local/sbin:/usr/local/bin:/usr/bin:/bin")
        inner_env.setdefault("HOME", "/root")
        inner_env.setdefault("LANG", "C.UTF-8")
        inner_env["PROOT_TMP_DIR"] = TMP_DIR
        inner_env["PROOT_LOADER"] = PROOT_LOADER
        inner_env["PROOT_NO_SECCOMP"] = "1"

        inner_cwd = cwd or "/"
        if not os.path.isdir(os.path.join(host_root, inner_cwd.lstrip("/"))):
            inner_cwd = "/"

        cmd = [PROOT, "-0", "-r", host_root, "-q", QEMU]
        for b in ("/dev", "/proc", "/sys"):
            cmd += ["-b", b]
        for b in EXTRA_BINDS:
            if b:
                cmd += ["-b", b]
        # Per-chroot extra binds requested via PROOT_EXTRA_BINDS="src:dst,src2:dst2"
        # src is relative to OUTER_ROOT (toolroot) or absolute on host.
        for kv in env_pairs:
            if kv.startswith("PROOT_EXTRA_BINDS="):
                spec = kv.split("=", 1)[1]
                for item in spec.split(","):
                    if not item or ":" not in item:
                        continue
                    src, dst = item.split(":", 1)
                    if not src.startswith("/"):
                        continue
                    # If src exists directly on host use it, else map under OUTER_ROOT
                    if os.path.isdir(src):
                        hsrc = src
                    else:
                        hsrc = os.path.join(OUTER_ROOT, src.lstrip("/"))
                    if os.path.isdir(hsrc) and dst.startswith("/"):
                        cmd += ["-b", f"{hsrc}:{dst}"]
        cmd += ["-w", inner_cwd]

        if userspec and userspec not in ("root", "0"):
            cmd += ["/usr/bin/chroot", "--userspec=" + userspec, "/", "/usr/bin/env",
                    "PATH=" + inner_env["PATH"], "HOME=" + inner_env.get("HOME", "/root")]
            cmd += argv
        else:
            cmd += argv

        def log_err(msg):
            with sock_lock:
                try:
                    send_frame(conn, 0x11, ("[broker] " + msg + "\n").encode())
                except Exception:
                    pass

        proc = subprocess.Popen(
            cmd, env=inner_env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, bufsize=0,
        )

        def pump_out(stream, ftype):
            try:
                while True:
                    chunk = stream.read(32768)
                    if not chunk:
                        break
                    with sock_lock:
                        send_frame(conn, ftype, chunk)
            except Exception:
                pass

        t_out = threading.Thread(target=pump_out, args=(proc.stdout, 0x10), daemon=True)
        t_err = threading.Thread(target=pump_out, args=(proc.stderr, 0x11), daemon=True)
        t_out.start()
        t_err.start()

        # Read stdin frames until EOF or exit
        try:
            while True:
                ft, fp = read_frame(conn)
                if ft is None or ft == 0x02:
                    try:
                        proc.stdin.close()
                    except Exception:
                        pass
                    break
                if ft == 0x01 and fp:
                    try:
                        proc.stdin.write(fp)
                        proc.stdin.flush()
                    except Exception:
                        pass
        except Exception:
            pass

        rc = proc.wait()
        t_out.join(timeout=10)
        t_err.join(timeout=10)
        with sock_lock:
            send_frame(conn, 0x12, struct.pack(">i", rc if rc >= 0 else 128 - rc))
    except Exception as e:
        try:
            with sock_lock:
                msg = f"[broker] error: {e}\n".encode()
                send_frame(conn, 0x11, msg)
                send_frame(conn, 0x12, struct.pack(">i", 125))
        except Exception:
            pass
    finally:
        try:
            conn.close()
        except Exception:
            pass
        if proc is not None and proc.poll() is None:
            try:
                proc.kill()
            except Exception:
                pass


def send_frame(conn, ftype, data):
    hdr = struct.pack(">BI", ftype, len(data))
    conn.sendall(hdr + data)


def main():
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", 0))
    srv.listen(128)
    port = srv.getsockname()[1]
    port_file = os.path.join(OUTER_ROOT, "tmp", ".proot-chroot.port")
    os.makedirs(os.path.dirname(port_file), exist_ok=True)
    tmp_pf = port_file + ".tmp"
    with open(tmp_pf, "w") as f:
        f.write(str(port))
    os.chmod(tmp_pf, 0o644)
    os.replace(tmp_pf, port_file)
    print(f"broker listening on 127.0.0.1:{port} (root={OUTER_ROOT})", flush=True)
    sys.stdout.flush()

    while True:
        try:
            conn, _ = srv.accept()
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            th = threading.Thread(target=handle, args=(conn,), daemon=True)
            th.start()
        except KeyboardInterrupt:
            break
        except Exception as e:
            print(f"accept error: {e}", file=sys.stderr, flush=True)
            time.sleep(0.1)


if __name__ == "__main__":
    main()
