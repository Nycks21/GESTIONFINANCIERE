import hashlib
import hmac
import os
import secrets
import time

ADMIN_PASSWORD = os.getenv("QRCOLLECT_ADMIN_PASSWORD", "admin")
ADMIN_TOKEN_SECRET = os.getenv("QRCOLLECT_TOKEN_SECRET", "change-this-secret")


def create_admin_token() -> str:
    expires = int(time.time()) + 8 * 60 * 60
    payload = f"{expires}"
    signature = hmac.new(ADMIN_TOKEN_SECRET.encode(), payload.encode(), hashlib.sha256).hexdigest()
    return f"{payload}.{signature}"


def validate_admin_token(token: str | None) -> bool:
    if not token:
        return False
    try:
        payload, signature = token.split(".", 1)
        expires = int(payload)
        expected = hmac.new(ADMIN_TOKEN_SECRET.encode(), payload.encode(), hashlib.sha256).hexdigest()
        return hmac.compare_digest(signature, expected) and expires > time.time()
    except (ValueError, AttributeError):
        return False

