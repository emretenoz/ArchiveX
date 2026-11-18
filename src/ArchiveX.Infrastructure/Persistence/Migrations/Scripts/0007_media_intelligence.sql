-- ArchiveX library schema, version 7 (Phase 13, media intelligence, non-AI). Additive only: no column, table or row from
-- versions 1-6 is changed or removed. MediaInfo is derived data (re-created by analysing the files again); deleting it never
-- touches an item, a file or a user-authored value.
--
-- One row per analysed item: the typed facts media analysis read from the file's bytes (ADR-091). Every fact column is NULL when
-- the file does not declare it or it could not be read; nothing is derived from the file name. Embedded tags (title, artist,
-- keywords ...) are kept here, apart from the user's own description and tags. Coordinates are written only when the user opted
-- in to storing locations (library setting media.location.store = '1'); has_location alone is recorded otherwise.
-- *_key columns hold the upper-invariant text that "contains" conditions compare with (SQLite's upper() is ASCII-only).
CREATE TABLE MediaInfo (
    item_id          TEXT    NOT NULL PRIMARY KEY REFERENCES LibraryItems (id) ON DELETE CASCADE,
    state            INTEGER NOT NULL CHECK (state BETWEEN 0 AND 4),
    stamp            TEXT    NOT NULL,
    analyzed_utc     INTEGER NOT NULL,
    category         INTEGER CHECK (category IN (1, 2, 3)),
    format           TEXT,
    detail           TEXT,
    issues           INTEGER NOT NULL DEFAULT 0,
    width            INTEGER CHECK (width > 0),
    height           INTEGER CHECK (height > 0),
    orientation      INTEGER CHECK (orientation BETWEEN 1 AND 8),
    rotation         INTEGER CHECK (rotation IN (0, 90, 180, 270)),
    frame_count      INTEGER CHECK (frame_count > 0),
    has_alpha        INTEGER CHECK (has_alpha IN (0, 1)),
    bit_depth        INTEGER CHECK (bit_depth > 0),
    color_profile    TEXT,
    duration_ms      INTEGER CHECK (duration_ms >= 0),
    frame_rate       REAL    CHECK (frame_rate > 0),
    bitrate          INTEGER CHECK (bitrate > 0),
    sample_rate      INTEGER CHECK (sample_rate > 0),
    channels         INTEGER CHECK (channels > 0),
    video_codec      TEXT,
    audio_codec      TEXT,
    has_audio        INTEGER CHECK (has_audio IN (0, 1)),
    taken_local      INTEGER,
    taken_offset_min INTEGER CHECK (taken_offset_min BETWEEN -1080 AND 1080),
    taken_source     INTEGER,
    camera_make      TEXT,
    camera_model     TEXT,
    lens             TEXT,
    exposure_s       REAL    CHECK (exposure_s > 0),
    f_number         REAL    CHECK (f_number > 0),
    iso              INTEGER CHECK (iso > 0),
    focal_mm         REAL    CHECK (focal_mm > 0),
    focal_35mm       INTEGER CHECK (focal_35mm > 0),
    has_location     INTEGER NOT NULL DEFAULT 0 CHECK (has_location IN (0, 1)),
    latitude         REAL    CHECK (latitude BETWEEN -90 AND 90),
    longitude        REAL    CHECK (longitude BETWEEN -180 AND 180),
    altitude_m       REAL,
    title            TEXT,
    artist           TEXT,
    album            TEXT,
    genre            TEXT,
    track            INTEGER CHECK (track > 0),
    track_count      INTEGER CHECK (track_count > 0),
    year             INTEGER CHECK (year BETWEEN 1 AND 9999),
    has_cover        INTEGER CHECK (has_cover IN (0, 1)),
    keywords         TEXT,
    camera_key       TEXT,
    artist_key       TEXT,
    album_key        TEXT,
    genre_key        TEXT,
    codec_key        TEXT,
    dhash            INTEGER,
    phash            INTEGER,
    pband0           INTEGER,
    pband1           INTEGER,
    pband2           INTEGER,
    pband3           INTEGER,
    visual_group     INTEGER,
    burst_group      INTEGER,
    CHECK (latitude IS NULL OR has_location = 1),
    CHECK ((phash IS NULL) = (pband0 IS NULL))
) STRICT;

CREATE INDEX IX_MediaInfo_State ON MediaInfo (state);
CREATE INDEX IX_MediaInfo_Width ON MediaInfo (width) WHERE width IS NOT NULL;
CREATE INDEX IX_MediaInfo_Height ON MediaInfo (height) WHERE height IS NOT NULL;
CREATE INDEX IX_MediaInfo_Duration ON MediaInfo (duration_ms) WHERE duration_ms IS NOT NULL;
CREATE INDEX IX_MediaInfo_Taken ON MediaInfo (taken_local) WHERE taken_local IS NOT NULL;

-- Visual similarity (ADR-093): the 64-bit perceptual hash split into four 16-bit bands. Two hashes within Hamming distance 11 share a
-- band within distance 2 (pigeonhole), so a lookup probes each band index with the 137 values within distance 2 of its own band.
CREATE INDEX IX_MediaInfo_PBand0 ON MediaInfo (pband0) WHERE pband0 IS NOT NULL;
CREATE INDEX IX_MediaInfo_PBand1 ON MediaInfo (pband1) WHERE pband1 IS NOT NULL;
CREATE INDEX IX_MediaInfo_PBand2 ON MediaInfo (pband2) WHERE pband2 IS NOT NULL;
CREATE INDEX IX_MediaInfo_PBand3 ON MediaInfo (pband3) WHERE pband3 IS NOT NULL;
CREATE INDEX IX_MediaInfo_VisualGroup ON MediaInfo (visual_group) WHERE visual_group IS NOT NULL;
CREATE INDEX IX_MediaInfo_BurstGroup ON MediaInfo (burst_group) WHERE burst_group IS NOT NULL;

-- Media analysis is on by default (technical facts and fingerprints stay in this catalog); storing coordinates is off by default.
-- INSERT OR IGNORE: a value the user already chose is never replaced.
INSERT OR IGNORE INTO Settings (key, value) VALUES ('media.analysis.enabled', '1');
INSERT OR IGNORE INTO Settings (key, value) VALUES ('media.location.store', '0');
