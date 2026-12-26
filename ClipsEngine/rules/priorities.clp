; ============================================================================
; IT Support Assistant - правила определения приоритета
; ----------------------------------------------------------------------------
; Механизм вывода:
;   1. Правила-признаки (salience 300..150) добавляют факты critical-case,
;      high-case, medium-case, low-case или triage-needed и причины.
;   2. Правила выбора (salience 120..80) срабатывают по старшинству и
;      фиксируют ЕДИНСТВЕННЫЙ priority-decided. Более слабые правила содержат
;      (not (priority-decided)) и не могут перезаписать решение.
;   3. Причины фильтруются по выбранному уровню при формировании ответа.
;
; Приоритеты: LOW, MEDIUM, HIGH, CRITICAL, NEEDS_TRIAGE.
; ============================================================================

; ---------------------------------------------------------------------------
; 1. Недостаточно информации
; ---------------------------------------------------------------------------
(defrule triage-missing-scope
   (declare (salience 320))
   (incident (affected-scope unknown))
   =>
   (assert (triage-needed))
   (assert (decision-reason (level NEEDS_TRIAGE)
      (text "Не указан масштаб проблемы (affected_scope = unknown)."))))

(defrule triage-missing-status
   (declare (salience 310))
   (incident (service-status unknown))
   =>
   (assert (triage-needed))
   (assert (decision-reason (level NEEDS_TRIAGE)
      (text "Не указано состояние сервиса (service_status = unknown)."))))

(defrule triage-other-without-service
   (declare (salience 300))
   (incident (category Other) (service-name ""))
   =>
   (assert (triage-needed))
   (assert (decision-reason (level NEEDS_TRIAGE)
      (text "Категория Other без названия затронутого сервиса не позволяет уверенно классифицировать проблему."))))

; ---------------------------------------------------------------------------
; 2. Признаки CRITICAL
; ---------------------------------------------------------------------------
(defrule critical-whole-service-unavailable
   (declare (salience 260))
   (incident (affected-scope whole_service) (service-status unavailable))
   =>
   (assert (critical-case))
   (assert (decision-reason (level CRITICAL)
      (text "Сервис недоступен для всех пользователей (масштаб whole_service, состояние unavailable)."))))

(defrule critical-team-unavailable
   (declare (salience 255))
   (incident (affected-scope team) (service-status unavailable))
   =>
   (assert (critical-case))
   (assert (decision-reason (level CRITICAL)
      (text "Сервис недоступен для всей команды (масштаб team, состояние unavailable)."))))

(defrule critical-service-unavailable
   (declare (salience 250))
   (incident (critical-service TRUE) (service-status unavailable))
   =>
   (assert (critical-case))
   (assert (decision-reason (level CRITICAL)
      (text "Недоступен критически важный сервис из списка критических."))))

(defrule critical-database-unavailable
   (declare (salience 245))
   (incident (category Database) (service-status unavailable))
   (or (incident (affected-scope several_users))
       (incident (affected-scope team))
       (incident (affected-scope whole_service)))
   =>
   (assert (critical-case))
   (assert (decision-reason (level CRITICAL)
      (text "Недоступна база данных, а проблема затрагивает нескольких пользователей или больше."))))

; ---------------------------------------------------------------------------
; 3. Признаки HIGH
; ---------------------------------------------------------------------------
(defrule high-several-users-unavailable
   (declare (salience 210))
   (incident (affected-scope several_users) (service-status unavailable))
   =>
   (assert (high-case))
   (assert (decision-reason (level HIGH)
      (text "Несколько пользователей не могут пользоваться сервисом (several_users, unavailable)."))))

(defrule high-team-degraded
   (declare (salience 205))
   (or (incident (affected-scope team) (service-status degraded))
       (incident (affected-scope team) (service-status intermittent)))
   =>
   (assert (high-case))
   (assert (decision-reason (level HIGH)
      (text "Сервис для всей команды работает с ограничениями или нестабильно."))))

(defrule high-whole-service-degraded
   (declare (salience 200))
   (or (incident (affected-scope whole_service) (service-status degraded))
       (incident (affected-scope whole_service) (service-status intermittent)))
   =>
   (assert (high-case))
   (assert (decision-reason (level HIGH)
      (text "Деградация затрагивает весь сервис целиком."))))

(defrule high-critical-service-degraded
   (declare (salience 195))
   (incident (critical-service TRUE) (service-status degraded))
   =>
   (assert (high-case))
   (assert (decision-reason (level HIGH)
      (text "Критически важный сервис работает с ограничениями."))))

(defrule high-server-database-degraded
   (declare (salience 190))
   (or (incident (category Server) (service-status degraded) (affected-scope several_users))
       (incident (category Database) (service-status degraded) (affected-scope several_users))
       (incident (category Server) (service-status intermittent) (affected-scope several_users))
       (incident (category Database) (service-status intermittent) (affected-scope several_users)))
   =>
   (assert (high-case))
   (assert (decision-reason (level HIGH)
      (text "Деградация серверного сервиса или базы данных затрагивает нескольких пользователей."))))

; ---------------------------------------------------------------------------
; 4. Признаки MEDIUM
; ---------------------------------------------------------------------------
(defrule medium-single-user-unavailable
   (declare (salience 160))
   (incident (affected-scope single_user) (service-status unavailable))
   =>
   (assert (medium-case))
   (assert (decision-reason (level MEDIUM)
      (text "Недоступен пользовательский компьютер или сервис у одного пользователя."))))

(defrule medium-several-users-degraded
   (declare (salience 155))
   (or (incident (affected-scope several_users) (service-status degraded))
       (incident (affected-scope several_users) (service-status intermittent))
       (incident (affected-scope several_users) (service-status operational)))
   =>
   (assert (medium-case))
   (assert (decision-reason (level MEDIUM)
      (text "Проблема затрагивает нескольких пользователей, но сервис не полностью недоступен."))))

(defrule medium-team-operational
   (declare (salience 150))
   (incident (affected-scope team) (service-status operational))
   =>
   (assert (medium-case))
   (assert (decision-reason (level MEDIUM)
      (text "Команда сообщает о проблеме при формально работающем сервисе."))))

; ---------------------------------------------------------------------------
; 5. Признаки LOW
; ---------------------------------------------------------------------------
(defrule low-single-user-minor
   (declare (salience 120))
   (or (incident (affected-scope single_user) (service-status degraded))
       (incident (affected-scope single_user) (service-status intermittent))
       (incident (affected-scope single_user) (service-status operational)))
   =>
   (assert (low-case))
   (assert (decision-reason (level LOW)
      (text "Один пользователь испытывает незначительные проблемы, сервис доступен."))))

; ---------------------------------------------------------------------------
; 6. Выбор единственного приоритета по старшинству
; ---------------------------------------------------------------------------
(defrule decide-triage
   (declare (salience 120))
   (triage-needed)
   (not (priority-decided))
   =>
   (assert (priority-decided (level NEEDS_TRIAGE) (rule "decide-triage"))))

(defrule decide-critical
   (declare (salience 110))
   (critical-case)
   (not (priority-decided))
   =>
   (assert (priority-decided (level CRITICAL) (rule "decide-critical"))))

(defrule decide-high
   (declare (salience 100))
   (high-case)
   (not (priority-decided))
   =>
   (assert (priority-decided (level HIGH) (rule "decide-high"))))

(defrule decide-medium
   (declare (salience 90))
   (medium-case)
   (not (priority-decided))
   =>
   (assert (priority-decided (level MEDIUM) (rule "decide-medium"))))

(defrule decide-low
   (declare (salience 80))
   (low-case)
   (not (priority-decided))
   =>
   (assert (priority-decided (level LOW) (rule "decide-low"))))

; Страховка: если ни одно правило не смогло классифицировать инцидент,
; он уходит на ручной разбор, а не получает выдуманный приоритет.
(defrule decide-fallback-triage
   (declare (salience 10))
   (not (priority-decided))
   =>
   (assert (priority-decided (level NEEDS_TRIAGE) (rule "decide-fallback-triage")))
   (assert (decision-reason (level NEEDS_TRIAGE)
      (text "Ни одно правило классификации не сработало: требуется ручной разбор."))))
