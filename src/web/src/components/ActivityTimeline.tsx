import type { ActivityTimeline as TimelineData } from '../api/dashboard';

const labels: Record<string, string> = {
  active: 'Активность — оценка', idle: 'Неактивность', unknown: 'Нет данных',
  'agent.start': 'Запуск агента', 'agent.stop': 'Закрытие агента',
  'system.lock': 'Блокировка Windows', 'system.unlock': 'Разблокировка Windows',
  'system.suspend': 'Переход в сон', 'system.resume': 'Пробуждение',
  'delivery.unavailable': 'Доставка событий недоступна', 'delivery.restored': 'Доставка восстановлена',
  'session.first-signal': 'Первый сигнал сессии', 'session.last-signal': 'Последний сигнал сессии'
  , 'reference.start': '09:00 — справочно', 'reference.lunch-start': '13:00 — справочно', 'reference.lunch-end': '14:00 — справочно', 'reference.end': '18:00 — справочно'
};
const time = (value: string) => new Date(value).toLocaleTimeString('ru-RU');

export function ActivityTimeline({ timeline }: { timeline?: TimelineData }) {
  if (!timeline) return <p>Хронология недоступна для этой версии сервера.</p>;
  const total = new Date(timeline.endUtc).getTime() - new Date(timeline.startUtc).getTime();
  return <div className="timeline-detail">
    <p>Выбранный день сервера ({timeline.timeZone ?? 'часовой пояс сервера'}); сегодня — до текущего момента. Время отметок показано по часам браузера.</p>
    <div className="timeline-bar" role="img" aria-label="Шкала: активность, неактивность и нет данных">
      {timeline.segments.map((segment, index) => {
        const duration = new Date(segment.endUtc).getTime() - new Date(segment.startUtc).getTime();
        return <span key={index} className={`timeline-${segment.kind}`} style={{ width: `${total > 0 ? 100 * duration / total : 0}%` }} title={`${labels[segment.kind]}: ${time(segment.startUtc)}–${time(segment.endUtc)}`} />;
      })}
      {timeline.markers.map((marker, index) => {
        const offset = new Date(marker.timeUtc).getTime() - new Date(timeline.startUtc).getTime();
        return <span aria-hidden="true" key={`marker-${index}`} className="timeline-marker" style={{ left: `${total > 0 ? Math.max(0, Math.min(100, 100 * offset / total)) : 0}%` }} title={`${labels[marker.kind] ?? 'Неизвестное событие'}: ${time(marker.timeUtc)}`} />;
      })}
      {(timeline.referenceMarkers ?? []).map((marker, index) => {
        const offset = new Date(marker.timeUtc).getTime() - new Date(timeline.startUtc).getTime();
        return <span aria-hidden="true" key={`reference-${index}`} className="timeline-reference" style={{ left: `${total > 0 ? Math.max(0, Math.min(100, 100 * offset / total)) : 0}%` }} title={labels[marker.kind] ?? 'Справочная отметка'} />;
      })}
    </div>
    <p>🟩 Активность — оценка · 🟨 Неактивность · ⬜ Нет данных</p>
    <p>Синие линии 09:00, 13:00, 14:00, 18:00 — только справка, не фильтр данных.</p>
    <details><summary>Отметки событий ({timeline.markers.length})</summary>
      {timeline.markers.length === 0 ? <p>Подтверждённых отметок нет.</p> : <ul>{timeline.markers.map((marker, index) => <li key={`${marker.timeUtc}-${index}`}>{time(marker.timeUtc)} — {labels[marker.kind] ?? 'Неизвестное событие'}</li>)}</ul>}
    </details>
    <p>Отсутствие отметки не доказывает, что событие не происходило. События могут поступить после восстановления связи.</p>
  </div>;
}
