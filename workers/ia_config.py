"""Shared constants for the APM Inactive Automation workers."""
MAX_WORKERS = 15  # matches Workers.Max in Models.cs
WORKER_PORTS = tuple(9323 + i for i in range(MAX_WORKERS))
ENV_PREFIX = "APM_IA_"
TN_HOST = "stavlts.tn.gov.in"
TN_URL = f"https://{TN_HOST}/"


def is_tn_tab(url) -> bool:
    """Worker Chromes open only TN, so an error page (TN or the network was down) is a TN tab that needs loading again."""
    url = (url or "").lower()
    return TN_HOST in url or url.startswith("chrome-error://")


def exit_with_parent(max_seconds: float | None = None) -> None:
    """Hard-exit this helper when the server that started it is gone, or after max_seconds.

    A helper orphaned by a server restart stays attached to its worker's TN tab; that tab then never
    accepts another attach, so every later check on that worker fails."""
    import ctypes, os, threading, time
    ppid, start = os.getppid(), time.monotonic()
    handle = ctypes.windll.kernel32.OpenProcess(0x00100000, False, ppid) if os.name == "nt" else None  # SYNCHRONIZE

    def watch() -> None:
        while True:
            if max_seconds and time.monotonic() - start > max_seconds:
                os._exit(4)
            if handle and ctypes.windll.kernel32.WaitForSingleObject(handle, 0) == 0:  # parent exited
                os._exit(3)
            if os.name != "nt" and os.getppid() != ppid:
                os._exit(3)
            time.sleep(2)

    threading.Thread(target=watch, daemon=True).start()
