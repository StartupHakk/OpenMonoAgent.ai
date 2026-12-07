# Session archive

Checkpoints never remove anything: they only change what the model is sent, and every
original turn stays in the session file. Compaction is different. It replaces the live
history with a summary (shown as the "Conversation summary" bubble and its reply when a
session is resumed) plus the most recent turns. The turns it replaces are not deleted:
they are moved to the session's archive.

## Where it lives

Next to the session file, in the sessions directory of the data directory
(`~/.openmono/sessions` by default):

```
<yyyy-MM-dd>_<session id>.jsonl            live history
<yyyy-MM-dd>_<session id>.checkpoints.json checkpoints of the live history
<yyyy-MM-dd>_<session id>.archive.jsonl    everything earlier compactions replaced
```

## Format

JSON lines, append-only (earlier lines are never rewritten). Each compaction appends a
marker line followed by one line per message it removed:

```json
{"type":"compaction","compaction":1,"archived_at":"2026-12-07T18:40:00Z","reason":"auto","turn_index":12,
 "messages_before":164,"messages_after":11,"archived_messages":156,"summary":"Summary: ...",
 "checkpoints":[ ...the checkpoints this compaction folded... ],"artifact_ids":["fileread_20261207183000_0123abcd"]}
{"type":"message","compaction":1,"index":1,"message":{"role":"user","content":"..."}}
{"type":"message","compaction":1,"index":2,"message":{"role":"assistant","content":"..."}}
```

`index` is the message's position in the history before that compaction. Messages that
the compaction kept (system prompt, recent turns) stay in the live file and are not
repeated in the archive, so the live file plus the archive hold the whole conversation.

The archive is written when the session is next saved, before the live file is rewritten;
if that write fails, the live file is left as it was.

Saved tool outputs (artifacts) are not removed by compaction. The ids an archived turn
referenced are listed in its marker line and can still be read with `ReadOutput`.

## Reading it

In the terminal UI:

```
/archive                                   list the archived compactions
/archive export                            export all archived messages as markdown
/archive export 2 json                     export compaction #2 as JSON
/archive export all html ~/archive.html    choose the format and the file
```

Exports go to `<data directory>/exports/session-<id>-archive[-n].<ext>` by default.
Deleting a session deletes its archive as well.
