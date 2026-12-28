# Telegram and email MCP

This configuration-only bundle connects the local `python -m backend.server` server over stdio under the namespace `telegram_mail`.

## Tools

- `server_status` — local configuration diagnostics without network calls or secrets.
- `telegram_get_me`, `telegram_get_chat`, `telegram_get_updates` — bot identity, chat lookup and incoming updates.
- `telegram_send_message` — send a text message through Telegram Bot API.
- `email_list_folders`, `email_list_messages`, `email_read_message` — read-only IMAP browsing. Reading a message uses `BODY.PEEK[]` and does not mark it as seen.
- `email_send` — send a plain-text or HTML email through SMTP to To/Cc/Bcc recipients.

## Configuration

Put `TELEGRAM_BOT_TOKEN` and the `MAIL_*`, `SMTP_*`, `IMAP_*` variables in the workspace `.env` file (see `.env.example`), then restart or reload this bundle. `server_status` reports which integrations are configured. Sending Telegram messages and emails are real, irreversible external actions; the model should confirm recipients and content first.

## Limitations

Telegram integration uses a Bot API token only. Email uses password-based SMTP/IMAP authentication (an app password where required by the provider); OAuth2, attachments on send, incoming message replies, HTML sanitization beyond script/style removal, and long-term update storage are not implemented. The repository includes a local credential-free demo stand for end-to-end verification; it is not used when the real `.env` is absent.
