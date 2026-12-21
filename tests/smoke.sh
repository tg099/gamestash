#!/usr/bin/env bash
# Release check against a disposable container and its own anonymous volumes.
set -euo pipefail
tmp=$(mktemp -d)
container=$(docker run -d -p 127.0.0.1:8080:8080 gamestash:smoke)
trap 'docker rm -fv "$container"; rm -rf "$tmp"' EXIT

check_server() {
    local body="" got
    for i in $(seq 1 30); do
        if body=$(curl -fsS http://127.0.0.1:8080/api/health 2>/dev/null); then break; fi
        sleep 2
    done
    docker logs "$container"
    echo "health: ${body:-<no answer>}"
    [ -n "$body" ] || { echo "::error::Container did not become healthy"; exit 1; }
    got=$(echo "$body" | jq -r .version)
    [ "$got" = "$VERSION" ] || { echo "::error::Image reports version '$got', expected '$VERSION'"; exit 1; }
    curl -fsS http://127.0.0.1:8080/ | grep -qi "<html" || { echo "::error::Web UI is not served"; exit 1; }
}

check_server
docker stop "$container"
docker cp "$container:/data/gamestash.db" "$tmp/fixture.db"

# Reproduce #6 on the image's own schema. Change the table leaf only, leaving the
# unique index out of sync. The third object must survive automatic repair.
python3 - "$tmp/fixture.db" <<'PY'
import sqlite3, sys
from pathlib import Path

path = Path(sys.argv[1])
db = sqlite3.connect(path)
with db:
    db.executemany("""INSERT INTO cache_objects(ident,uri,service,host,created_at,last_access)
                      VALUES ('steam',?,'steam','cdn',1,1)""", [('/test-a',), ('/test-b',), ('/keep-c',)])
root = db.execute("SELECT rootpage FROM sqlite_schema WHERE name='cache_objects'").fetchone()[0]
size = db.execute('PRAGMA page_size').fetchone()[0]
db.close()
with path.open('r+b') as f:
    f.seek((root - 1) * size)
    page = f.read(size)
    assert page[0] == 13 and page.count(b'/test-b') == 1
    f.seek((root - 1) * size)
    f.write(page.replace(b'/test-b', b'/test-a'))
PY

# Use the runtime UID, real /data mapping and the empty failure marker from 0.3.3.
docker run --rm -i --volumes-from "$container" --entrypoint sh gamestash:smoke -ec '
    test ! -s /data/gamestash.db-wal
    cat > /data/gamestash.db
    : > /data/gamestash.db.repair-failed
' < "$tmp/fixture.db"
docker start "$container"
check_server
docker stop "$container"
docker cp "$container:/data/gamestash.db" "$tmp/recovered.db"
python3 - "$tmp/recovered.db" <<'PY'
import sqlite3, sys
db = sqlite3.connect(sys.argv[1])
assert db.execute('PRAGMA integrity_check').fetchall() == [('ok',)]
assert not db.execute('PRAGMA foreign_key_check').fetchall()
assert db.execute('SELECT uri FROM cache_objects NOT INDEXED').fetchall() == [('/keep-c',)]
db.close()
PY

# The documented offline command must also work against the stopped container.
docker run --rm --volumes-from "$container" gamestash:smoke repair-db
