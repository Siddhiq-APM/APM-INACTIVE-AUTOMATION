"""Keeps each worker's TN sign-in across a Chrome or PC restart.

Chrome forgets TN's session cookie when it closes. The login monitor saves each worker's TN cookies, encrypted for
this Windows user (DPAPI), and puts them back once into a freshly launched Chrome. It only helps while TN still
accepts that session; otherwise the login form appears and the CAPTCHA is typed as usual.
"""
import ctypes
import json
from ctypes import wintypes
from pathlib import Path

import ia_config

FOLDER = Path(__file__).resolve().parents[1] / "data" / "profiles" / "unified_profile"


class _Blob(ctypes.Structure):
    _fields_ = [("size", wintypes.DWORD), ("data", ctypes.POINTER(ctypes.c_char))]


def _dpapi(data: bytes, protect: bool) -> bytes:
    crypt = ctypes.windll.crypt32
    source = _Blob(len(data), ctypes.cast(ctypes.create_string_buffer(data, len(data)), ctypes.POINTER(ctypes.c_char)))
    result = _Blob()
    call = crypt.CryptProtectData if protect else crypt.CryptUnprotectData
    if not call(ctypes.byref(source), None, None, None, None, 0, ctypes.byref(result)):
        raise OSError("Windows could not encrypt or decrypt the saved session.")
    try:
        return ctypes.string_at(result.data, result.size)
    finally:
        ctypes.windll.kernel32.LocalFree(result.data)


def _load(slot: int) -> list:
    try:
        return json.loads(_dpapi((FOLDER / f"session_{slot}.dpapi").read_bytes(), False))
    except (OSError, ValueError):
        return []


def launched(slot: int) -> None:
    """Called by whoever starts a new worker Chrome (slot from 1): its saved sign-in is to be put back."""
    FOLDER.mkdir(parents=True, exist_ok=True)
    (FOLDER / f"session_{slot}.restore").touch()


async def keep(context, page, slot: int, state: str) -> None:
    """One pass for one worker: put the sign-in back into a fresh Chrome, or save the one that is working."""
    marker = FOLDER / f"session_{slot}.restore"
    if marker.exists():
        if state == "unknown":
            return  # still loading
        saved = _load(slot)
        marker.unlink(missing_ok=True)  # once only: TN may have ended that session
        if saved and state != "in":
            await context.add_cookies(saved)
            await page.goto(ia_config.TN_URL, wait_until="commit", timeout=40000)
        return
    if state != "in":
        return
    cookies = await context.cookies(ia_config.TN_URL)
    if not cookies or cookies == _load(slot):
        return
    FOLDER.mkdir(parents=True, exist_ok=True)
    (FOLDER / f"session_{slot}.dpapi").write_bytes(_dpapi(json.dumps(cookies).encode("utf-8"), True))
