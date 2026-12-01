# Switching from LanCache

Gamestash imports what LanCache has already downloaded, in place. Every file in LanCache's cache is
exactly one 1 MiB slice in Gamestash's cache, so Gamestash only records where each one lies. Nothing is
copied (there is rarely room for a second copy of a multi-terabyte cache) and nothing is downloaded again.

The DNS setup stays as it is: the LanCache DNS (for example the Technitium LanCache app) keeps sending the
game domains to an address, which becomes Gamestash's instead of LanCache's.

## Before you start

- Gamestash is installed and you have created the admin account.
- You know where LanCache's cache folder is on the host: the folder that holds the two-character folders
  `00` … `ff`, or a `cache` folder with them inside. On Unraid this is typically `/mnt/cache/lancache/cache`.
- Use the direct pool path on Unraid (`/mnt/cache/…`), not `/mnt/user/…`.

## Steps

1. **Stop the LanCache container.** Otherwise nginx keeps writing and deleting files in the folder while
   Gamestash reads it. Don't remove the container yet.
2. **Mount the folder into Gamestash**, read-write:
   - Unraid: set **LanCache cache** in the template to the folder and apply. The template already sets
     `GAMESTASH_IMPORT_DIR=/lancache`.
   - Docker: add `-v /path/to/lancache/cache:/lancache` and `-e GAMESTASH_IMPORT_DIR=/lancache`.

   Read-write, because after the import Gamestash deletes old files there when the cache needs room.
3. **Check.** In Gamestash, *Settings → Switching from LanCache → Check*. Gamestash reads every file and
   shows what it can import per platform, and what it skips and why (unfinished downloads, damaged files).
   Nothing is changed. A warning about recently changed files means LanCache is still running.
4. **Import.** Gamestash indexes the files. This keeps running when you leave the page, can be
   cancelled and continues where it stopped. PCs downloading from the cache meanwhile come first.
5. **Point the DNS at Gamestash** (see [DNS setup](dns.md)) and remove the LanCache container.

## Afterwards

The folder belongs to Gamestash from now on:

- **There is no way back to LanCache.** LanCache must never run on that folder again.
- **Don't change the path** in the template or the volume mapping after the import; Gamestash finds the
  files only there.
- New downloads go to Gamestash's own cache folder. Old LanCache files are removed over time like any other
  cached data, oldest first, and by the automatic tidy-up once Gamestash knows which game versions they
  belong to.

## Troubleshooting

- **"Folder not found"**: the folder isn't mounted at `GAMESTASH_IMPORT_DIR`, or the container wasn't
  restarted after changing the mapping.
- **Files belong to another user**: LanCache ran with a different PUID. The check says so. On Unraid,
  `chown -R nobody:users /mnt/cache/lancache/cache` in the terminal fixes it; elsewhere use the user the
  Gamestash container runs as (`99:100` by default).
- **The check finds nothing**: the folder is probably one level too high or too low. It has to contain
  the `00` … `ff` folders, or a `cache` folder that does.
