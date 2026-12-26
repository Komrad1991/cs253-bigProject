; ============================================================================
; IT Support Assistant - дополнительные решения экспертной системы
; ----------------------------------------------------------------------------
; После выбора приоритета CLIPS определяет:
;   notify   - нужно ли срочное уведомление ответственного;
;   clarify  - нужно ли запросить дополнительную информацию;
;   auto     - можно ли автоматически продолжить обработку;
;   admin    - требуется ли участие администратора.
; Каждое решение сопровождается причиной и именем правила.
; ============================================================================

; ---------------------------------------------------------------------------
; Уведомление
; ---------------------------------------------------------------------------
(defrule notify-critical
   (declare (salience 70))
   (priority-decided (level CRITICAL))
   =>
   (assert (action (kind notify) (value TRUE) (rule "notify-critical")
      (reason "Критический приоритет требует срочного уведомления ответственного."))))

(defrule notify-high-unavailable
   (declare (salience 65))
   (priority-decided (level HIGH))
   (incident (service-status unavailable))
   =>
   (assert (action (kind notify) (value TRUE) (rule "notify-high-unavailable")
      (reason "Высокий приоритет при полной недоступности сервиса требует уведомления."))))

(defrule notify-high-critical-service
   (declare (salience 64))
   (priority-decided (level HIGH))
   (incident (critical-service TRUE))
   =>
   (assert (action (kind notify) (value TRUE) (rule "notify-high-critical-service")
      (reason "Проблема затронула критически важный сервис на уровне HIGH."))))

; ---------------------------------------------------------------------------
; Уточнение
; ---------------------------------------------------------------------------
(defrule clarify-triage
   (declare (salience 60))
   (priority-decided (level NEEDS_TRIAGE))
   =>
   (assert (action (kind clarify) (value TRUE) (rule "clarify-triage")
      (reason "Для уверенной классификации не хватает сведений: нужны уточняющие вопросы."))))

; ---------------------------------------------------------------------------
; Автоматическая обработка
; ---------------------------------------------------------------------------
(defrule auto-low
   (declare (salience 55))
   (priority-decided (level LOW))
   =>
   (assert (action (kind auto) (value TRUE) (rule "auto-low")
      (reason "Низкий приоритет можно обрабатывать автоматически по стандартному регламенту."))))

(defrule auto-medium
   (declare (salience 54))
   (priority-decided (level MEDIUM))
   =>
   (assert (action (kind auto) (value TRUE) (rule "auto-medium")
      (reason "Средний приоритет можно обрабатывать автоматически с уведомлением по SLA."))))

; ---------------------------------------------------------------------------
; Участие администратора
; ---------------------------------------------------------------------------
(defrule admin-critical
   (declare (salience 50))
   (priority-decided (level CRITICAL))
   =>
   (assert (action (kind admin) (value TRUE) (rule "admin-critical")
      (reason "Критический инцидент требует немедленного участия администратора."))))

(defrule admin-high
   (declare (salience 49))
   (priority-decided (level HIGH))
   =>
   (assert (action (kind admin) (value TRUE) (rule "admin-high")
      (reason "Инцидент высокого приоритета передаётся администратору."))))

(defrule admin-server-database-outage
   (declare (salience 48))
   (incident (service-status unavailable))
   (or (incident (category Server)) (incident (category Database)))
   =>
   (assert (action (kind admin) (value TRUE) (rule "admin-server-database-outage")
      (reason "Недоступность сервера или базы данных требует участия администратора."))))

; ---------------------------------------------------------------------------
; Явные отрицательные решения с объяснением (salience ниже правил TRUE)
; ---------------------------------------------------------------------------
(defrule notify-not-required
   (declare (salience 5))
   (priority-decided)
   (not (action (kind notify) (value TRUE)))
   =>
   (assert (action (kind notify) (value FALSE) (rule "notify-not-required")
      (reason "Приоритет не требует срочного уведомления ответственного."))))

(defrule clarify-not-required
   (declare (salience 4))
   (priority-decided)
   (not (action (kind clarify) (value TRUE)))
   =>
   (assert (action (kind clarify) (value FALSE) (rule "clarify-not-required")
      (reason "Сведений достаточно для классификации, уточнение не требуется."))))

(defrule auto-not-allowed
   (declare (salience 3))
   (priority-decided)
   (not (action (kind auto) (value TRUE)))
   =>
   (assert (action (kind auto) (value FALSE) (rule "auto-not-allowed")
      (reason "Инцидент требует ручного разбора, автоматическое продолжение запрещено."))))

(defrule admin-not-required
   (declare (salience 2))
   (priority-decided)
   (not (action (kind admin) (value TRUE)))
   =>
   (assert (action (kind admin) (value FALSE) (rule "admin-not-required")
      (reason "Участие администратора на этом этапе не требуется."))))
