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

# Reproduce a duplicate key and a detached cache leaf on the image's own schema.
# Leave the indexes and slice mappings intact as independent evidence.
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
offset = (root - 1) * size
original = path.read_bytes()[offset:offset + size]
assert original[0] == 13 and original.count(b'/test-b') == 1

db = sqlite3.connect(path)
with db:
    db.execute("""INSERT INTO cache_objects(id,ident,uri,service,host,grp,total,stored_bytes,slice_count,created_at,last_access)
                  VALUES (80,'steam','/recovered','steam','cdn','test',16,16,1,1,2)""")
    db.execute("INSERT INTO cache_slices(object_id,idx,size) VALUES(80,0,16)")
db.close()

# Move the last cell to a single-row leaf outside the table tree.
data = bytearray(path.read_bytes())
page = data[offset:offset + size]
assert page[0] == 13 and int.from_bytes(page[3:5], 'big') == 4
cell = page[int.from_bytes(page[14:16], 'big'):int.from_bytes(page[12:14], 'big')]
assert b'/recovered' in cell
leaf = bytearray(size)
leaf[0] = 13
leaf[3:5] = (1).to_bytes(2, 'big')
leaf[5:7] = leaf[8:10] = (size - len(cell)).to_bytes(2, 'big')
leaf[-len(cell):] = cell
data[offset:offset + size] = original.replace(b'/test-b', b'/test-a')
data.extend(leaf)
data[28:32] = (len(data) // size).to_bytes(4, 'big')
path.write_bytes(data)
PY

# Use the runtime UID, real /data mapping and the failure marker from 0.3.4.
docker run --rm -i --volumes-from "$container" --entrypoint sh gamestash:smoke -ec '
    test ! -s /data/gamestash.db-wal
    cat > /data/gamestash.db
    printf %s cache-keys-v1 > /data/gamestash.db.repair-failed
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
assert db.execute('SELECT uri FROM cache_objects NOT INDEXED ORDER BY id').fetchall() == [('/keep-c',), ('/recovered',)]
assert db.execute('SELECT object_id,idx,size FROM cache_slices').fetchall() == [(80,0,16)]
db.close()
PY

# The documented offline command must also work against the stopped container.
docker run --rm --volumes-from "$container" gamestash:smoke repair-db
