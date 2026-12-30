import { Activity } from 'lucide-react';
import './stack-comparison.css';

const format = new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 2 });
// Медианы замера из benchmarks/results.json от 30.12.2026.
const rows = [
  ['.NET 8.0.34', 1, 27288.95, 18.7, 59.4, 172.2],
  ['Go 1.27.5', 1, 25542.57, 22.5, 38.9, 142.5],
  ['.NET 8.0.34', 4, 81122.77, 35.2, 75.1, 139.2],
  ['Go 1.27.5', 4, 48414.99, 22.9, 40.5, 206.9],
] as const;

export default function StackComparison() {
  return <section className="stack-comparison orders-section" aria-labelledby="stack-results-heading">
    <div className="stack-comparison-intro">
      <h2 id="stack-results-heading"><Activity size={19} aria-hidden="true"/>Обработка платёжного JSON-конверта</h2>
      <p>Обе программы разбирают один JSON, сериализуют его обратно, повторно читают и проверяют значения полей.</p>
      <p>30 декабря 2026 года · Windows 10 x64, сборка 19045 · 8 логических CPU, настройки рантаймов рассчитаны на 4.</p>
    </div>
    <div className="table-scroll" tabIndex={0} role="region" aria-label="Таблица сравнительных замеров">
      <table>
        <caption>Медианы пяти прогонов</caption>
        <thead><tr>
          <th scope="col">Стек</th>
          <th scope="col">Исполнители</th>
          <th scope="col">Операций/с</th>
          <th scope="col">p50, мкс</th>
          <th scope="col">p95, мкс</th>
          <th scope="col">p99, мкс</th>
        </tr></thead>
        <tbody>
          {rows.map(([stack, workers, throughput, p50, p95, p99]) => <tr key={stack + workers}>
            <th scope="row">{stack}</th>
            <td>{workers}</td>
            <td>{format.format(throughput)}</td>
            <td>{format.format(p50)}</td>
            <td>{format.format(p95)}</td>
            <td>{format.format(p99)}</td>
          </tr>)}
        </tbody>
      </table>
    </div>
    <div className="stack-comparison-intro">
      <p>По 25 000 измеряемых операций на исполнителя после 8 000 операций прогрева. p50, p95 и p99 показывают время, в которое укладываются 50, 95 и 99 процентов операций каждого прогона.</p>
      <p>Замер охватывает JSON и проверку полей. Сеть, PostgreSQL, брокер и Saga находятся вне измерения. Размер образов, запуск, CPU и память требуют отдельного контейнерного прогона.</p>
    </div>
  </section>;
}
