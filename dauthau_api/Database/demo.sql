DO $demo$
DECLARE
    it bigint;
    medical bigint;
    inbox bigint;
BEGIN
    IF (SELECT revision FROM configuration_revision WHERE singleton) <> 0 THEN
        RETURN;
    END IF;

    INSERT INTO recipients(name,email) VALUES ('Phòng Đấu thầu','phongthau@example.test') RETURNING id INTO inbox;
    INSERT INTO recipients(name,email,is_active) VALUES ('Nhóm Kỹ thuật','kythuat@example.test',false);

    INSERT INTO keyword_groups(name,min_score,weights)
      VALUES ('Công nghệ thông tin',4,'{"TITLE":6,"SCOPE":5,"DESCRIPTION":2,"PDF_CONTENT":4}') RETURNING id INTO it;
    INSERT INTO keyword_groups(name,min_score,weights)
      VALUES ('Thiết bị y tế',4,'{"TITLE":6,"SCOPE":5,"DESCRIPTION":2,"PDF_CONTENT":4}') RETURNING id INTO medical;
    INSERT INTO group_recipients VALUES (it,inbox),(medical,inbox);

    INSERT INTO keywords(group_id,keyword_text,match_mode,required_keywords,exclude_keywords,search_scopes,weight_score)
    VALUES
      (it,'máy chủ','EXACT_PHRASE','{}','{"thanh lý"}','{TITLE,SCOPE,PDF_CONTENT}',1),
      (it,'bảo mật mạng','ALL_TOKENS','{}','{}','{TITLE,SCOPE,PDF_CONTENT}',1),
      (it,'camera giám sát','EXACT_PHRASE','{"lắp đặt"}','{}','{TITLE,SCOPE,PDF_CONTENT}',1),
      (medical,'thiết bị y tế','EXACT_PHRASE','{}','{}','{TITLE,SCOPE,PDF_CONTENT}',1);
    UPDATE configuration_revision SET revision=1 WHERE singleton;
END
$demo$;

