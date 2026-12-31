"""Modular mkarchiso execution backends."""

from .base import Backend, BuildSpec, find_iso, root_command
from .container import ContainerBackend
from .native import NativeBackend
from .proot import ProotBackend

__all__ = ["Backend", "BuildSpec", "NativeBackend", "ContainerBackend", "ProotBackend", "find_iso", "root_command"]


def get_backend(name: str):
    backends = {
        "native": NativeBackend,
        "podman": lambda: ContainerBackend("podman"),
        "docker": lambda: ContainerBackend("docker"),
        "proot": ProotBackend,
    }
    if name not in backends:
        raise ValueError(f"Unknown backend {name!r}; choose from {', '.join(backends)}")
    return backends[name]()
