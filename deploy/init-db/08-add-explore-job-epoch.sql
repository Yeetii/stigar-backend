-- Idempotent migration for existing databases. Fresh installs run this file after 01-init.sql.
-- Epoch 1 means every row whose stored exploreTilesEpoch is 0/null is rediscovered on the next poll.
INSERT INTO job_epochs (job_type, epoch) VALUES
    ('activity.exploreTiles', 1)
ON CONFLICT (job_type) DO NOTHING;
