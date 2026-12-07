namespace LogServerD;

public static class KestrelSettings
{
    // 사용자 지정 JSON의 표준 Kestrel 섹션을 읽는다. 환경 변수의 __ 구분자도 지원한다.
    public static ConfigurationRoot Load(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var source = new ConfigurationBuilder().AddJsonFile(fullPath, optional: false, reloadOnChange: false)
            .AddEnvironmentVariables().Build();
        try
        {
            var section = source.GetSection("Kestrel");
            if (!section.GetSection("Endpoints").GetChildren().Any())
                throw new InvalidOperationException("Kestrel.Endpoints에 HTTP/HTTPS 주소를 지정하세요. 기존 listen/https 설정은 지원하지 않습니다.");
            var values = section.AsEnumerable().Where(x => x.Value is not null)
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var key in values.Keys.ToArray())
            {
                if (!key.Contains(":Certificates:", StringComparison.OrdinalIgnoreCase) &&
                    !key.Contains(":Certificate:", StringComparison.OrdinalIgnoreCase)) continue;
                // 입력용 빈 인증서 항목은 전달하지 않아 Kestrel의 개발 인증서 폴백을 유지한다.
                if (string.IsNullOrWhiteSpace(values[key])) { values.Remove(key); continue; }
                if (key.EndsWith(":Path", StringComparison.OrdinalIgnoreCase) || key.EndsWith(":KeyPath", StringComparison.OrdinalIgnoreCase))
                    values[key] = System.IO.Path.GetFullPath(values[key]!, System.IO.Path.GetDirectoryName(fullPath)!);
            }
            return (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        }
        finally { (source as IDisposable)?.Dispose(); }
    }
}
