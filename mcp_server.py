"""Entrypoint used by Hermes, including when started outside the repository."""

import os
import argparse

if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--env-file")
    args = parser.parse_args()
    if args.env_file:
        os.environ["TELEGRAM_MAIL_ENV_FILE"] = args.env_file
    from backend.server import mcp

    mcp.run()
