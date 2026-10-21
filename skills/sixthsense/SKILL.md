---
name: sixthsense
description: Look things up in the user's personal knowledge base (SixthSense) and in the services they connected to it (Outlook mail and calendar, OneDrive, OneNote, To Do), and save what is worth remembering. Use when the user refers to their notes, documents, emails, meetings, files or tasks, or asks you to remember something.
---

# SixthSense

SixthSense is the user's knowledge gateway: their notes and imported files, plus live access to services they connected (Microsoft 365 today). If the `sixthsense` MCP server is available, prefer its tools (`search_knowledge`, `read_note`, `remember`, `list_connections`, `search_connected`, `read_connected`, `save_connected`); this skill does the same over the REST API.

## Setup

- `SIXTHSENSE_URL`: the server, e.g. `https://6thsen.se` or `http://127.0.0.1:7070` for `sixthsense serve` (the default if unset).
- `SIXTHSENSE_API_KEY`: needed for a hosted server (the user creates one under **Account**); not needed locally.

```bash
SS="${SIXTHSENSE_URL:-http://127.0.0.1:7070}/api/v1"
AUTH=(-H "Authorization: Bearer ${SIXTHSENSE_API_KEY:-none}")
```

All commands below print compact markdown meant for you to read.

## The user's knowledge (what they saved)

```bash
# Relevant excerpts with note ids and where they came from. mode: Local (specific) or Global (broad themes)
curl -s "${AUTH[@]}" "$SS/context" -H 'Content-Type: application/json' -d '{"query":"northwind SSO requirements","mode":"Local","topK":8}'

# One note in full (id from the excerpts: "note:<id>")
curl -s "${AUTH[@]}" "$SS/notes/<id>" | jq -r '.markdown'

# Remember something (one focused note per fact or decision; [[Title]] links to other notes)
curl -s "${AUTH[@]}" "$SS/notes" -H 'Content-Type: application/json' -d '{"title":"Decision: SSO in December","markdown":"…","source":"agent"}'
```

## Connected services (live; mail, calendar, files, …)

Search first, then read or save by `ref`. Results say when an item is already saved in the knowledge.

```bash
# What is connected, and which sources each service has
curl -s "${AUTH[@]}" "$SS/connectors?format=markdown"

# Search. q is optional (no q = newest items; upcoming events for calendars).
# source: mail, calendar, files, onenote, todo (comma separated; omit for all)
# since / until: ISO dates (2026-10-01) or relative: 7d, 2w, 3m, 1y ago; +14d ahead
curl -s -G "${AUTH[@]}" "$SS/connectors/microsoft/search" --data-urlencode "q=budget" -d source=mail -d since=30d -d format=markdown
curl -s -G "${AUTH[@]}" "$SS/connectors/microsoft/search" -d source=calendar -d until=+7d -d format=markdown

# Read one item in full (emails with sender and recipients, events with attendees, files converted to text)
curl -s -G "${AUTH[@]}" "$SS/connectors/item" --data-urlencode "ref=microsoft:mail:AAMk…" -d format=markdown

# Save items into the knowledge (they keep their origin; saving again updates the note)
curl -s "${AUTH[@]}" "$SS/connectors/save" -H 'Content-Type: application/json' -d '{"refs":["microsoft:mail:AAMk…"],"folderPath":null}'
```

Anything else in Microsoft 365 the user granted (filtered mail queries, folders, calendars, OneNote sections, To Do lists, profile): call Microsoft Graph v1.0 directly, read-only, as the user. JSON comes back; use `$select`/`$top`, and pass `@odata.nextLink` back as the next `path`.

```bash
curl -s -G "${AUTH[@]}" "$SS/connectors/microsoft/api" --data-urlencode 'path=me/mailFolders/inbox/messages?$filter=isRead eq false&$select=subject,from,receivedDateTime&$top=10'
```

Plain keywords work for every account. Work and school mailboxes also understand Outlook syntax (`from:bob`, `subject:budget`, `hasattachments:yes`); personal Outlook.com mailboxes may ignore it, so fall back to plain words if it finds nothing.

## Guidelines

- Search the knowledge first for anything the user wrote down or saved; search connected services for mail, meetings, files and tasks, or when the knowledge has nothing.
- Cite where facts came from: note ids, or the item's source and link.
- Save only what the user asks to keep or what is clearly worth remembering, not everything you read.
- If a service "needs to be connected again" or isn't connected, tell the user to do that in SixthSense under **Connectors**; you can't connect services yourself.
