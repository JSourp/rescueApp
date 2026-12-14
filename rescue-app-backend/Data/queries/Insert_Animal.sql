-- This script inserts animal records into the public.animals table.
-- The date_created and date_updated columns use dynamic PostgreSQL date arithmetic.

INSERT INTO public.animals(
    animal_type, name, breed, date_of_birth, gender, weight, story, adoption_status, date_created, date_updated, created_by_user_id, updated_by_user_id, current_foster_user_id
)
VALUES 
    -- Record 1
    ('Cat', 'Orange Tabby Momma', 'Domestic Shorthair', '2025-06-28 00:00:00+00', 'Female', 6, 'With Eliane', 'Not Yet Available', NOW() - 0 * INTERVAL '1 day', NOW() - 0 * INTERVAL '1 day', 'dc3a2aec-348e-48d4-9664-836619af371b', 'dc3a2aec-348e-48d4-9664-836619af371b', NULL),
    -- Record 2
    ('Cat', 'Orange Tabby Kitten 1', 'Domestic Shorthair', '2026-04-19 00:00:00+00', 'Unknown', 3, 'With Eliane', 'Not Yet Available', NOW() - 0 * INTERVAL '1 day', NOW() - 0 * INTERVAL '1 day', 'dc3a2aec-348e-48d4-9664-836619af371b', 'dc3a2aec-348e-48d4-9664-836619af371b', NULL),
    -- Record 3
    ('Cat', 'Orange Tabby Kitten 2', 'Domestic Shorthair', '2026-04-19 00:00:00+00', 'Unknown', 3, 'With Eliane', 'Not Yet Available', NOW() - 0 * INTERVAL '1 day', NOW() - 0 * INTERVAL '1 day', 'dc3a2aec-348e-48d4-9664-836619af371b', 'dc3a2aec-348e-48d4-9664-836619af371b', NULL),
    -- Record 4
    ('Cat', 'Orange Tabby Kitten 3', 'Domestic Shorthair', '2026-04-19 00:00:00+00', 'Unknown', 3, 'With Eliane', 'Not Yet Available', NOW() - 0 * INTERVAL '1 day', NOW() - 0 * INTERVAL '1 day', 'dc3a2aec-348e-48d4-9664-836619af371b', 'dc3a2aec-348e-48d4-9664-836619af371b', NULL),
    -- Record 5
    ('Cat', 'Orange Tabby Kitten 4', 'Domestic Shorthair', '2026-04-19 00:00:00+00', 'Unknown', 3, 'With Eliane', 'Not Yet Available', NOW() - 0 * INTERVAL '1 day', NOW() - 0 * INTERVAL '1 day', 'dc3a2aec-348e-48d4-9664-836619af371b', 'dc3a2aec-348e-48d4-9664-836619af371b', NULL);