import { Activity } from 'lucide-react';
import './stack-comparison.css';

const format = new Intl.NumberFormat('ru-RU', { maximumFractionDigits: 2 });
// Медианы замера из benchmarks/results.json от 30.12.2026.
const windowsRows = [
  ['.NET 8.0.34', 1, 27288.95, 18.7, 59.4, 172.2],
  ['Go 1.27.5', 1, 25542.57, 22.5, 38.9, 142.5],
  ['.NET 8.0.34', 4, 81122.77, 35.2, 75.1, 139.2],
  ['Go 1.27.5', 4, 48414.99, 22.9, 40.5, 206.9],
] as const;

// Медианы замера из артефакта Linux CI 52815941204, SHA 37cb149.
const linuxRows = [
  ['.NET 8.0.428 (SDK)', 1, 70006.79, 10.1, 23.16, 30.04],
  ['Go 1.27.5', 1, 231797.08, 4.04, 4.49, 8.21],
  ['.NET 8.0.428 (SDK)', 4, 163584.70, 24.08, 33.54, 42.56],
  ['Go 1.27.5', 4, 527607.97, 6.84, 8.51, 17.76],
] as const;

const platforms = [
  { title: 'Windows', environment: 'Windows 10 x64, сборка 19045. 8 логических CPU, рантаймы настроены на 4.', rows: windowsRows },
  { title: 'Linux', environment: 'Ubuntu на GitHub Actions, linux/amd64. Лимиты контейнера — 4 CPU и 1 ГиБ RAM.', rows: linuxRows },
] as const;

export default function StackComparison() {
  return <section className="stack-comparison orders-section" aria-labelledby="stack-results-heading">
    <div className="stack-comparison-intro">
      <h2 id="stack-results-heading"><Activity size={19} aria-hidden="true"/>Обработка платёжного JSON-конверта</h2>
      <p>Обе программы разбирают один JSON, сериализуют его обратно, повторно читают и проверяют значения полей.</p>
    </div>
    {platforms.map(({ title, environment, rows }) => <div key={title}>
      <div className="stack-comparison-intro">
        <h3>{title}</h3>
        <p>{environment}</p>
      </div>
      <div className="table-scroll" tabIndex={0} role="region" aria-label={`Сравнительные замеры — ${title}`}>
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
    </div>)}
    <div className="stack-comparison-intro">
      <p>По 25 000 измеряемых операций на исполнителя после 8 000 операций прогрева. p50, p95 и p99 показывают время, в которое укладываются 50, 95 и 99 процентов операций каждого прогона.</p>
      <p>Замер охватывает JSON и проверку полей. Сеть, PostgreSQL, брокер и Saga находятся вне измерения. Размер образов, запуск, CPU и память требуют отдельного контейнерного прогона.</p>
    </div>
  </section>;
}
