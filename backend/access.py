"""Access to Hermes is independent of Mini App administrator rights."""


def parse_allowed_users(value: str) -> frozenset[int] | None:
    """Only a standalone wildcard permits all senders."""
    if value.strip() == "*":
        return None
    ids = set()
    for part in value.split(","):
        item = part.strip()
        if not item.isascii() or not item.isdecimal() or int(item) <= 0:
            raise ValueError("TELEGRAM_ALLOWED_USERS должен содержать ID через запятую или *")
        ids.add(int(item))
    return frozenset(ids)
