SET client_encoding = 'UTF8';

-- Исправляем пользователя
UPDATE users SET full_name = 'Преподаватель' 
WHERE id = '99999999-9999-9999-9999-999999999999';

-- Исправляем преподавателя
UPDATE teachers SET department = 'Преподаватель' 
WHERE id = 'eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee';

-- Исправляем дисциплину
UPDATE disciplines SET name = 'Лучший' 
WHERE id = 'dddddddd-dddd-dddd-dddd-dddddddddddd';

-- Исправляем период
UPDATE periods SET name = 'Лучший преподаватель 2026' 
WHERE id = '33333333-aaaa-3333-aaaa-333333333333';

-- Вопросы проще удалить и создать заново (ID автоинкрементные)
-- Если уже есть ответы на эти вопросы, сначала удали их (см. ниже в комментарии)
DELETE FROM questions WHERE survey_template_id = '44444444-aaaa-4444-aaaa-444444444444';

INSERT INTO questions (survey_template_id, text, type_id) VALUES 
('44444444-aaaa-4444-aaaa-444444444444', 'Иванов Иван Иванович', 1),
('44444444-aaaa-4444-aaaa-444444444444', 'Петрова Мария Сергеевна', 1),
('44444444-aaaa-4444-aaaa-444444444444', 'Смирнов Алексей Владимирович', 1);