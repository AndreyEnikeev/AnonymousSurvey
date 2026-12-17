using SecureChannel;
using System.Security.Cryptography;

/// <summary>Локальные проверки библиотеки SecureChannel.</summary>
internal static class Program
{
    /// <summary>Проверяет выполнение условия.</summary>
    /// <param name="ok">Результат проверки.</param>
    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Условие проверки не выполнено.");
    }

    /// <summary>Проверяет, что действие вызывает ожидаемое исключение.</summary>
    /// <typeparam name="T">Тип исключения.</typeparam>
    /// <param name="action">Проверяемое действие.</param>
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Ожидалось исключение {typeof(T).Name}.");
    }

    /// <summary>Запускает проверки защищённого канала.</summary>
    /// <returns>Ноль при успехе, единица при наличии ошибок.</returns>
    private static async Task<int> Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("Лабораторная работа № 7. Проверка SecureChannel");
        Console.WriteLine("Проверяем библиотеку локально без Docker. Приложение и Wireshark показываем отдельно.\nВ тестах с подменой отказ в приёме означает успешную защиту.");

        (int Point, string Title, string Action, string Expected, string Result, Func<Task> Run)[] checks =
        [
            (1, "Штатная работа канала",
                "Проверяем ECDH, подпись ECDSA, длину ключа AES и формат записи.",
                "Обе стороны получат общий секрет. Ошибочные данные будут отклонены.",
                "Секреты совпали, подпись верна. Некорректные ключи и записи отклонены.",
                CheckFoundationAsync),
            (1, "",
                "Дважды соединяемся по TCP. Затем по очереди меняем ключ, подпись и подтверждения Finished.",
                "При новом соединении ключи изменятся. Каждая подмена прервёт обмен.",
                "Два соединения установлены с разными ключами, все четыре подмены обнаружены.",
                HandshakeChecks.RunAsync),
            (1, "",
                "Клиент отправляет сообщения разного размера. Сервер возвращает их обратно.",
                "Каждый ответ побайтно совпадёт с исходным сообщением.",
                "Все четыре сообщения вернулись без изменений.",
                () => ConnectionChecks.RunAsync("Обмен")),
            (2, "Конфиденциальность данных",
                "Дважды отправляем фразу «Проверка защищённого обмена» в одном соединении.",
                "В обеих записях фраза будет скрыта, а шифротексты будут различаться.",
                "Фраза не найдена. Одинаковые сообщения зашифрованы по-разному.",
                () => ConnectionChecks.RunAsync("Конфиденциальность")),
            (3, "Проверка целостности",
                "Меняем один бит первого байта шифротекста, сохраняя исходный тег AES-GCM.",
                "Проверка тега выявит изменение до передачи данных приложению.",
                "Тег не прошёл проверку. Сообщение отклонено, канал закрыт.",
                () => ConnectionChecks.RunAsync("Шифротекст")),
            (3, "",
                "Оставляем шифротекст прежним и меняем один бит в самом теге.",
                "Получатель отклонит сообщение с неверным тегом.",
                "Сообщение отклонено, канал закрыт.",
                () => ConnectionChecks.RunAsync("Тег")),
            (4, "Перестановка записей",
                "Отправляем запись № 1 раньше записи № 0.",
                "Получатель ждёт № 0 и должен сразу отклонить № 1.",
                "Нарушение порядка обнаружено до расшифрования. Канал закрыт.",
                () => ConnectionChecks.RunAsync("Перестановка")),
            (4, "",
                "У записи № 1 меняем номер на ожидаемый № 0. Данные и тег оставляем прежними.",
                "Номер участвует в формировании nonce и AAD, поэтому тег не совпадёт.",
                "Номер прошёл проверку порядка, но проверка тега выявила подмену. Канал закрыт.",
                () => ConnectionChecks.RunAsync("Перенумерация")),
            (5, "Повтор записи",
                "Передаём запись № 0, проверяем её приём и повторяем те же байты.",
                "После первого приёма ожидается № 1. Повтор № 0 должен быть отклонён.",
                "Первое сообщение принято один раз. Повтор отклонён, канал закрыт.",
                () => ConnectionChecks.RunAsync("Повтор")),
            (6, "Проверка ключа сервера",
                "Подключаемся к доверенному серверу и читаем большой поток частями по 1 000 байт.",
                "Подпись будет принята, а собранные данные совпадут с исходными.",
                "Соединение установлено. Все 150 000 байт совпали.",
                TrustChecks.OriginalAsync),
            (6, "",
                "Сервер подписывает рукопожатие другим ключом. У клиента остаётся исходный ключ проверки.",
                "Клиент разорвёт соединение на этапе рукопожатия.",
                "Клиент отклонил чужую подпись до обмена прикладными данными.",
                TrustChecks.ForeignAsync),
            (7, "Замена доверенного ключа",
                "В тесте указываем клиенту открытый ключ второго сервера как доверенный.",
                "Теперь подпись второго сервера пройдёт проверку.",
                "Второй сервер принят. Все 150 000 байт переданы без изменений.",
                TrustChecks.ReplacedAsync),
            (7, "",
                "Моделируем в памяти клиента, посредника и сервер. Сравниваем запрос и ответ.",
                "После смены доверенного ключа посредник сможет менять данные в обоих направлениях.",
                "Сервер получил зелёный цвет, а клиент увидел подтверждение синего.",
                TrustModelChecks.RunAsync)
        ];

        int passed = 0;
        int number = 0;
        foreach (var check in checks)
        {
            if (check.Title.Length > 0) Console.WriteLine($"\n{check.Point}. {check.Title}");
            Console.WriteLine($"\n  Проверка {++number} из {checks.Length}");
            Console.WriteLine($"  Действие: {check.Action}");
            Console.WriteLine($"  Ожидаем:  {check.Expected}");
            try
            {
                await check.Run();
                Console.WriteLine($"  [УСПЕХ] {check.Result}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [ОШИБКА] Проверка {number} не пройдена. {ex.Message}");
            }
        }

        Console.WriteLine($"\nВсего проверок: {checks.Length}. Пройдено: {passed}. Ошибок: {checks.Length - passed}.");
        return passed == checks.Length ? 0 : 1;
    }

    /// <summary>Проверяет криптографические операции и формат записей.</summary>
    /// <returns>Задача проверки.</returns>
    private static async Task CheckFoundationAsync()
    {
        using var a = ChannelCrypto.CreateEphemeralKey();
        using var b = ChannelCrypto.CreateEphemeralKey();
        var pub = b.ExportSubjectPublicKeyInfo();
        var left = ChannelCrypto.Agree(a, pub);
        var right = ChannelCrypto.Agree(b, a.ExportSubjectPublicKeyInfo());
        Check(left.Length == 32 && left.SequenceEqual(right));
        CryptographicOperations.ZeroMemory(left);
        CryptographicOperations.ZeroMemory(right);
        Reject<CryptographicException>(() => ChannelCrypto.Agree(a, [.. pub, 0]));
        using var signer = ChannelCrypto.CreateSigningKey();
        var signature = signer.SignData(pub, HashAlgorithmName.SHA256);
        Check(signer.VerifyData(pub, signature, HashAlgorithmName.SHA256));
        using var cipher = ChannelCrypto.CreateCipher(RandomNumberGenerator.GetBytes(32));
        Reject<CryptographicException>(() => ChannelCrypto.CreateCipher(new byte[16]));

        using var stream = new MemoryStream();
        var record = new ChannelRecord(RecordType.ClientHello, 123, pub);
        await record.WriteAsync(stream);
        stream.Position = 0;
        var copy = await ChannelRecord.ReadAsync(stream);
        Check(copy.Header == record.Header && copy.Payload.SequenceEqual(pub));
        var header = record.Header.Encode();
        Check(header[9] == 123);
        header[0]++;
        Reject<InvalidDataException>(() => RecordHeader.Decode(header));
        Reject<InvalidDataException>(() => new RecordHeader((RecordType)99, 0, 1).Encode());
        Reject<InvalidDataException>(() => new RecordHeader(RecordType.Finished, 0, 65537).Encode());
        stream.SetLength(stream.Length - 1);
        stream.Position = 0;
        try
        {
            await ChannelRecord.ReadAsync(stream);
            throw new Exception("Принята неполная запись.");
        }
        catch (EndOfStreamException) { }
    }
}
