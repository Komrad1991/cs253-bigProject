; ============================================================================
; IT Support Assistant - шаблоны фактов
; ----------------------------------------------------------------------------
; Все входные данные приходят из MCP-сервера (C#) в виде одного факта incident.
; Результат вывода собирается из фактов priority-decided, decision-reason и
; action. Никаких вычислений приоритета вне CLIPS нет.
; ============================================================================

(deftemplate incident
   (slot title (default ""))
   (slot description (default ""))
   (slot category (default Other))
   (slot service-name (default ""))
   (slot affected-scope (default unknown))
   (slot service-status (default unknown))
   (slot critical-service (type SYMBOL) (default FALSE))
   (slot reported-at (default "")))

; Промежуточные факты-признаки. Они позволяют нескольким правилам независимо
; добавлять причины, а итоговое правило выбирает приоритет по старшинству.
(deftemplate triage-needed)
(deftemplate critical-case)
(deftemplate high-case)
(deftemplate medium-case)
(deftemplate low-case)

; Объяснение, почему выбран именно этот приоритет. Уровень нужен, чтобы в ответ
; попадали только причины выбранного приоритета.
(deftemplate decision-reason
   (slot level)
   (slot text))

; Выбранный приоритет и имя сработавшего правила.
(deftemplate priority-decided
   (slot level)
   (slot rule))

; Дополнительное решение экспертной системы.
(deftemplate action
   (slot kind)
   (slot value (type SYMBOL))
   (slot reason)
   (slot rule))
