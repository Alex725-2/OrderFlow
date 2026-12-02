namespace OrderFlow.Infrastructure.Caching;

internal static class RedisCacheScripts
{
    // KEYS: маркеры поколений. ARGV: для каждого маркера новая кандидатура токена
    // и срок в мс (0 — бессрочно). Устанавливаем только отсутствующие маркеры.
    // Возвращаем актуальные токены в порядке KEYS, включая созданные этим вызовом.
    internal const string GetOrInitialize = """
        local tokens = {}
        for i, key in ipairs(KEYS) do
            local token = redis.call('GET', key)
            if not token then
                token = ARGV[2 * i - 1]
                local ttl = tonumber(ARGV[2 * i])
                if ttl > 0 then redis.call('SET', key, token, 'PX', ttl)
                else redis.call('SET', key, token) end
            end
            tokens[i] = token
        end
        return tokens
        """;

    // KEYS: маркеры поколений, последним — версионированный ключ данных.
    // ARGV: ожидаемые токены по порядку. Устаревший или отсутствующий маркер
    // даёт промах, даже если JSON под прежним ключом ещё существует.
    internal const string ReadCurrent = """
        for i = 1, #KEYS - 1 do
            if redis.call('GET', KEYS[i]) ~= ARGV[i] then return false end
        end
        return redis.call('GET', KEYS[#KEYS])
        """;

    // KEYS: маркеры поколений, ключ данных и ключ блокировки.
    // ARGV: ожидаемые токены, JSON, срок данных в мс и токен владельца.
    // Возвращаем 0 при смене поколения, -1 при утрате блокировки и 1 после записи.
    internal const string WriteCurrent = """
        local count = #KEYS - 2
        for i = 1, count do
            if redis.call('GET', KEYS[i]) ~= ARGV[i] then return 0 end
        end
        if redis.call('GET', KEYS[count + 2]) ~= ARGV[count + 3] then return -1 end
        redis.call('SET', KEYS[count + 1], ARGV[count + 1], 'PX', ARGV[count + 2])
        return 1
        """;

    // KEYS[1] — ключ блокировки, ARGV[1] — токен владельца.
    // Сравнение и удаление атомарны, поэтому старый владелец не удалит новую блокировку.
    internal const string ReleaseLock = """
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        return redis.call('DEL', KEYS[1])
        """;

    // KEYS: маркеры, затронутые событием. ARGV: новый токен и срок в мс для
    // каждого маркера (0 — бессрочно). Сначала меняем все токены одной MSET,
    // затем в том же скрипте задаём TTL индивидуальным маркерам.
    internal const string Rotate = """
        local values = {}
        for i, key in ipairs(KEYS) do
            values[2 * i - 1] = key
            values[2 * i] = ARGV[2 * i - 1]
        end
        redis.call('MSET', unpack(values))
        for i, key in ipairs(KEYS) do
            local ttl = tonumber(ARGV[2 * i])
            if ttl > 0 then redis.call('PEXPIRE', key, ttl) end
        end
        return 1
        """;
}
