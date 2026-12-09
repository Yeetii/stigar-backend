-- Idempotent migration: migrate.sh applies this to existing databases, and the
-- docker-entrypoint-initdb.d mount applies it on fresh installs as well.
-- Explore tiles are stored per user and per zoom so the Explorer overlay can be served
-- without a Statshunters dependency. Packed keys are (x << zoom) | y: z17 needs 34 bits,
-- so the keys array is BIGINT[] while tile coordinates stay plain INTEGER.
CREATE TABLE IF NOT EXISTS explore_user_tiles (
    user_id           TEXT NOT NULL,
    zoom              SMALLINT NOT NULL,
    x                 INTEGER NOT NULL,
    y                 INTEGER NOT NULL,
    visits            INTEGER NOT NULL DEFAULT 1,
    first_activity_id TEXT,
    first_seen_at     TIMESTAMPTZ,
    PRIMARY KEY (user_id, zoom, x, y)
);

CREATE TABLE IF NOT EXISTS explore_activity_tiles (
    activity_id TEXT NOT NULL,
    user_id     TEXT NOT NULL,
    zoom        SMALLINT NOT NULL,
    keys        BIGINT[] NOT NULL,
    PRIMARY KEY (activity_id, zoom)
);

CREATE TABLE IF NOT EXISTS explore_tile_payload (
    user_id     TEXT NOT NULL,
    zoom        SMALLINT NOT NULL,
    payload     JSONB NOT NULL,
    computed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, zoom)
);

-- Read paths for per-user/per-zoom lookups (backfill and payload rebuild).
CREATE INDEX IF NOT EXISTS idx_explore_user_tiles_user_zoom
    ON explore_user_tiles (user_id, zoom);

CREATE INDEX IF NOT EXISTS idx_explore_activity_tiles_user_zoom
    ON explore_activity_tiles (user_id, zoom);

CREATE INDEX IF NOT EXISTS idx_explore_tile_payload_user_zoom
    ON explore_tile_payload (user_id, zoom);
