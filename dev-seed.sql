-- Deterministic mock data for local development and agent testing.
--
-- Applied by `./dev.sh seed`. Every row has a fixed id and uses ON CONFLICT DO
-- NOTHING, so the seed can be re-run safely and will not overwrite local edits.
-- All ids start with "mock-" so seeded rows are easy to recognise.

-- 1. Mock Strava user. The id doubles as the athlete id used by the activities.
INSERT INTO users (id, user_name, first_name, last_name, refresh_token, access_token,
                   token_expires_at, strava_scope, sync_status)
VALUES (
    'mock-user', 'mock_runner', 'Mock', 'Runner',
    'mock-refresh-token', 'mock-access-token', 4102444800, 'read,activity:read_all',
    '{"totalActivitiesOnStrava":3,"syncedActivities":3,"processedActivities":{"summitedPeaks":1,"visitedPaths":1,"visitedAreas":1},"updatedAtUtc":"2026-01-01T00:00:00Z"}'::jsonb
)
ON CONFLICT (id) DO NOTHING;

-- 2. Fixed session. Authenticate with the cookie:
--    curl -b 'session=11111111-1111-1111-1111-111111111111' http://127.0.0.1:7071/api/user
INSERT INTO sessions (id, user_id, created_at_utc)
VALUES ('11111111-1111-1111-1111-111111111111', 'mock-user', NOW())
ON CONFLICT (id) DO NOTHING;

-- 3. Activities. summary_polyline is a real encoded polyline so the GeoJSON
--    activity endpoints return LineString features instead of failing.
INSERT INTO activities (
    id, user_id, name, description, sport_type, start_date, start_date_local, timezone,
    start_lat_lng, end_lat_lng, distance, moving_time, elapsed_time, calories,
    total_elevation_gain, elev_high, elev_low, average_speed, max_speed, athlete_count,
    polyline, summary_polyline, processing_status
)
VALUES
    ('mock-activity-1', 'mock-user', 'Morning Run', 'Mock data', 'Run',
     '2026-01-10T07:00:00Z', '2026-01-10T08:00:00Z', 'Europe/Stockholm',
     ARRAY[59.3300, 18.0600]::real[], ARRAY[59.3400, 18.0620]::real[],
     5200, 1800, 1950, 420, 85, 62, 18, 2.9, 4.1, 1,
     'o{biJ_jfmBoKwQwQwQwQfEoKvQ', 'o{biJ_jfmBoKwQwQwQwQfEoKvQ',
     '{"summitedPeaksEpoch":1,"visitedPathsEpoch":1,"visitedAreasEpoch":1,"sportTypeExcluded":false,"lastUpdatedAtUtc":"2026-01-11T00:00:00Z"}'::jsonb),
    ('mock-activity-2', 'mock-user', 'Weekend Trail', 'Mock data', 'TrailRun',
     '2026-01-11T09:00:00Z', '2026-01-11T10:00:00Z', 'Europe/Stockholm',
     ARRAY[59.3000, 17.9500]::real[], ARRAY[59.3200, 17.9580]::real[],
     12400, 5400, 6100, 890, 410, 320, 95, 2.3, 3.8, 4,
     '_`}hJozplBg^g^wj@g^_q@nK', '_`}hJozplBg^g^wj@g^_q@nK',
     '{"summitedPeaksEpoch":1,"visitedPathsEpoch":1,"visitedAreasEpoch":1,"sportTypeExcluded":false,"lastUpdatedAtUtc":"2026-01-12T00:00:00Z"}'::jsonb),
    ('mock-activity-3', 'mock-user', 'Ski Tour', 'Mock data', 'BackcountrySki',
     '2026-01-12T08:00:00Z', '2026-01-12T09:00:00Z', 'Europe/Oslo',
     ARRAY[60.1000, 10.0000]::real[], ARRAY[60.1100, 10.0200]::real[],
     8100, 4200, 4800, 610, 520, 1180, 720, 1.9, 3.2, 2,
     '_hymJ_c`|@g^o}@g^o}@', '_hymJ_c`|@g^o}@g^o}@',
     '{"summitedPeaksEpoch":1,"visitedPathsEpoch":1,"visitedAreasEpoch":1,"sportTypeExcluded":false,"lastUpdatedAtUtc":"2026-01-13T00:00:00Z"}'::jsonb)
ON CONFLICT (id) DO NOTHING;

-- 4. Peaks near the mock routes (z12 tiles computed from their coordinates).
INSERT INTO peaks (id, name, elevation, tile_x, tile_y, geom)
VALUES
    ('mock-peak-1', 'Mockberget', 612, 2253, 1204, ST_SetSRID(ST_MakePoint(18.0630, 59.3320), 4326)),
    ('mock-peak-2', 'Lilla Mocken', 540, 2253, 1204, ST_SetSRID(ST_MakePoint(18.0650, 59.3350), 4326)),
    ('mock-peak-3', 'Mocktoppen', 720, 2162, 1186, ST_SetSRID(ST_MakePoint(10.0200, 60.1100), 4326))
ON CONFLICT (id) DO NOTHING;

-- 5. Protected area and admin boundary for the area/grid endpoints.
INSERT INTO protected_areas (id, name, area_type, tile_x, tile_y, geom, properties)
VALUES (
    'mock-area-1', 'Mock Nature Reserve', 'nature_reserve', 2252, 1205,
    ST_SetSRID(ST_MakeEnvelope(17.9500, 59.3000, 17.9700, 59.3300), 4326),
    '{"leisure":"nature_reserve"}'::jsonb
)
ON CONFLICT (id) DO NOTHING;

INSERT INTO admin_boundaries (
    id, osm_id, osm_type, admin_level, name, geom, properties, metrics_version, metrics_generation
)
VALUES (
    'mock-boundary-1', 1000001, 'relation', 6, 'Mock Municipality',
    ST_SetSRID(ST_MakeEnvelope(17.8000, 59.2000, 18.2000, 59.5000), 4326),
    '{"name:en":"Mock Municipality"}'::jsonb, 1, 1
)
ON CONFLICT (id) DO NOTHING;

-- 6. Curated peak group.
INSERT INTO peaks_groups (id, parent_id, name, amount_of_peaks, peak_ids, boundary)
VALUES (
    '11111111-1111-1111-1111-222222222222', NULL, 'Mock peaks', 3,
    ARRAY['mock-peak-1', 'mock-peak-2', 'mock-peak-3'], NULL
)
ON CONFLICT (id) DO NOTHING;

-- 7. Processed results so summits / visited paths / visited areas are non-empty.
INSERT INTO activity_summits (activity_id, user_id, peak_id)
VALUES
    ('mock-activity-1', 'mock-user', 'mock-peak-1'),
    ('mock-activity-2', 'mock-user', 'mock-peak-2'),
    ('mock-activity-3', 'mock-user', 'mock-peak-3')
ON CONFLICT DO NOTHING;

INSERT INTO activity_visited_tiles (activity_id, user_id, tile_x, tile_y, highway_ids)
VALUES
    ('mock-activity-1', 'mock-user', 2253, 1204, ARRAY['way/1001', 'way/1002']),
    ('mock-activity-2', 'mock-user', 2252, 1205, ARRAY['way/2001']),
    ('mock-activity-3', 'mock-user', 2162, 1186, ARRAY['way/3001'])
ON CONFLICT DO NOTHING;

INSERT INTO activity_visited_areas (activity_id, user_id, area_id)
VALUES ('mock-activity-2', 'mock-user', 'mock-area-1')
ON CONFLICT DO NOTHING;

-- 8. A couple of synced settings for the user-sync endpoints.
INSERT INTO user_sync_items (id, user_id, category, key, updated_at, deleted, value)
VALUES
    ('mock-sync-1', 'mock-user', 'settings', 'theme', 1704067200, FALSE, '"dark"'::jsonb),
    ('mock-sync-2', 'mock-user', 'settings', 'units', 1704067200, FALSE, '"metric"'::jsonb)
ON CONFLICT (id) DO NOTHING;
