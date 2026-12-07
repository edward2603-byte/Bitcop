import type { ActivityTimeline as TimelineData } from '../api/dashboard';
import { useState } from 'react';

const labels: Record<string, string> = {
  active: 'Активность — оценка', idle: 'Неактивность', unknown: 'Неактивность по правилу (сигналов нет)',
  'agent.start': 'Запуск агента', 'agent.stop': 'Закрытие агента',
  'system.lock': 'Блокировка Windows', 'system.unlock': 'Разблокировка Windows',
  'system.suspend': 'Переход в сон', 'system.resume': 'Пробуждение',
  'delivery.unavailable': 'Доставка событий недоступна', 'delivery.restored': 'Доставка восстановлена',
  'session.first-signal': 'Первый сигнал сессии', 'session.last-signal': 'Последний сигнал сессии'
};
const time = (value: string) => new Date(value).toLocaleTimeString('ru-RU');

export function ActivityTimeline({ timeline }: { timeline?: TimelineData }) {
  const [zoom, setZoom] = useState(1);
  if (!timeline) return <p>Хронология недоступна для этой версии сервера.</p>;
  const start = new Date(timeline.startUtc).getTime();
  // The server provides the next local midnight, including 23/25-hour DST days.
  // Older servers omit it; their unfinished days keep the original 24-hour scale.
  const fullEnd = timeline.fullDayEndUtc ? new Date(timeline.fullDayEndUtc).getTime() : NaN;
  const fullDuration = fullEnd - start;
  const observedDuration = new Date(timeline.endUtc).getTime() - start;
  const total = Number.isFinite(fullDuration) && fullDuration > 0 && fullDuration <= 48 * 3600000
    ? fullDuration : observedDuration > 24 * 3600000 && observedDuration <= 48 * 3600000 ? observedDuration : 24 * 3600000;
  const ticks = Array.from({ length: Math.ceil(total / 3600000) }, (_, index) => start + index * 3600000);
  const visibleMarkers = timeline.markers.filter(marker => marker.kind !== 'delivery.unavailable' && marker.kind !== 'delivery.restored');
  return <div className="timeline-detail">
    <p>Выбранный день сервера ({timeline.timeZone ?? 'часовой пояс сервера'}). Данные сегодня показаны до текущего момента; оставшаяся часть дня пуста. Время отметок показано по часам браузера.</p>
    <div className="timeline-zoom" aria-label="Масштаб шкалы"><span>Масштаб: </span>{[1, 4, 12].map(value => <button key={value} type="button" aria-pressed={zoom === value} onClick={() => setZoom(value)}>{value}×</button>)}</div>
    <div className="timeline-scroll"><div className="timeline-surface" style={{ width: `${zoom * 100}%`, minWidth: `${ticks.length * 38}px` }}><div className="timeline-axis" aria-label="Часовая шкала">{ticks.map(tick => <span key={tick} style={{ left: `${100 * (tick - start) / total}%` }}>{time(new Date(tick).toISOString()).slice(0, 5)}</span>)}</div><div className="timeline-bar" role="img" aria-label="Шкала: активность и неактивность">
      {timeline.segments.map((segment, index) => {
        const duration = new Date(segment.endUtc).getTime() - new Date(segment.startUtc).getTime();
        return <span key={index} className={`timeline-${segment.kind}`} style={{ width: `${total > 0 ? 100 * duration / total : 0}%` }} title={`${labels[segment.kind]}: ${time(segment.startUtc)}–${time(segment.endUtc)}`} />;
      })}
      {visibleMarkers.map((marker, index) => {
        const offset = new Date(marker.timeUtc).getTime() - new Date(timeline.startUtc).getTime();
        return <span aria-hidden="true" key={`marker-${index}`} className="timeline-marker" style={{ left: `${total > 0 ? Math.max(0, Math.min(100, 100 * offset / total)) : 0}%` }} title={`${labels[marker.kind] ?? 'Неизвестное событие'}: ${time(marker.timeUtc)}`} />;
      })}
    </div></div></div>
    <p>🟩 Активность — оценка · 🟨 Неактивность, включая периоды без сигналов по принятому правилу.</p>
    <details><summary>Интервалы подробно ({timeline.segments.length})</summary>
      <p>Начало и конец показаны по часам браузера. Интервалы активности и неактивности по сигналам — оценки.</p>
      <ol className="timeline-intervals">{timeline.segments.map((segment, index) => {
        const seconds = Math.max(0, Math.floor((new Date(segment.endUtc).getTime() - new Date(segment.startUtc).getTime()) / 1000));
        return <li key={`${segment.startUtc}-${index}`}><b>{labels[segment.kind]}</b>: {time(segment.startUtc)}–{time(segment.endUtc)} ({Math.floor(seconds / 3600)} ч {Math.floor(seconds % 3600 / 60)} мин {seconds % 60} с)</li>;
      })}</ol>
    </details>
    <details><summary>Отметки событий ({visibleMarkers.length})</summary>
      {visibleMarkers.length === 0 ? <p>Подтверждённых отметок нет.</p> : <ul>{visibleMarkers.map((marker, index) => <li key={`${marker.timeUtc}-${index}`}>{time(marker.timeUtc)} — {labels[marker.kind] ?? 'Неизвестное событие'}</li>)}</ul>}
    </details>
    <p>Отсутствие отметки не доказывает, что событие не происходило. События могут поступить после восстановления связи.</p>
  </div>;
}
