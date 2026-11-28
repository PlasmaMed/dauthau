BEGIN;
LOCK TABLE keyword_groups, keywords IN SHARE ROW EXCLUSIVE MODE;

INSERT INTO keyword_groups (name, min_score, weights)
VALUES ('Plasma – Khí và vật tư y tế', 1,
        '{"TITLE":1,"SCOPE":1,"DESCRIPTION":1,"PDF_CONTENT":1}')
ON CONFLICT (name) DO NOTHING;

WITH requested(keyword_text) AS (
    VALUES
      ('khí AirMAC'), ('khí Argon'), ('Argon y tế'),
      ('Máy phát tia Plasma lạnh'), ('Plasma'), ('Plasma lạnh'),
      ('Điều trị vết thương'), ('Khí y tế'), ('Vật tư y tế tiêu hao'),
      ('Oxy y tế'), ('khí Oxy lỏng'), ('hóa chất'),
      ('vật tư xét nghiệm'), ('sinh phẩm y tế'), ('vật tư y tế'),
      ('khí CO2'), ('khí N2 lỏng'), ('vật tư tiêu hao'), ('thiết bị y tế')
), inserted AS (
    INSERT INTO keywords (group_id, keyword_text, match_mode, required_keywords,
                          exclude_keywords, search_scopes, weight_score, is_active)
    SELECT g.id, r.keyword_text, 'EXACT_PHRASE', ARRAY[]::text[], ARRAY[]::text[],
           ARRAY['TITLE','SCOPE','DESCRIPTION','PDF_CONTENT'], 1, true
    FROM keyword_groups g CROSS JOIN requested r
    WHERE g.name = 'Plasma – Khí và vật tư y tế'
      AND NOT EXISTS (
        SELECT 1 FROM keywords k
        WHERE k.group_id = g.id AND lower(k.keyword_text) = lower(r.keyword_text)
      )
    RETURNING id
)
UPDATE configuration_revision SET revision = revision + 1
WHERE singleton AND EXISTS (SELECT 1 FROM inserted);

COMMIT;

SELECT k.keyword_text, k.match_mode, k.is_active
FROM keywords k JOIN keyword_groups g ON g.id = k.group_id
WHERE g.name = 'Plasma – Khí và vật tư y tế'
ORDER BY k.id;
