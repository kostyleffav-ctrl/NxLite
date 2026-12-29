using NxLite.Protocol;

namespace NxLite.Server;

sealed class ServerOptions
{
    public int Port = ProtocolInfo.DefaultPort;
    public string Bind = "0.0.0.0";
    public string? Password;
    public int Quality = 70;      // качество JPEG, 1..100
    public int MaxFps = 30;
    public int TileSize = 64;     // кратно 8 — совпадает с блоками JPEG
    public int CacheSlots = 4096; // ~64 МБ на клиенте при тайле 64x64
    public bool Lossless;         // PNG вместо JPEG
    public string Capture = "auto"; // auto | dxgi | gdi
    public bool NoTls;              // отключить шифрование
    public string? CertPath;        // свой сертификат .pfx
    public string? CertPassword;

    public static ServerOptions? Parse(string[] args)
    {
        var o = new ServerOptions();
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Нет значения для {args[i]}");
                switch (args[i].ToLowerInvariant())
                {
                    case "--port": o.Port = int.Parse(Next()); break;
                    case "--bind": o.Bind = Next(); break;
                    case "--password": o.Password = Next(); break;
                    case "--quality": o.Quality = Math.Clamp(int.Parse(Next()), 1, 100); break;
                    case "--fps": o.MaxFps = Math.Clamp(int.Parse(Next()), 1, 120); break;
                    case "--tile": o.TileSize = Math.Clamp(int.Parse(Next()) / 8 * 8, 16, 256); break;
                    case "--cache": o.CacheSlots = Math.Clamp(int.Parse(Next()), 16, 65536); break;
                    case "--lossless": o.Lossless = true; break;
                    case "--no-tls": o.NoTls = true; break;
                    case "--cert": o.CertPath = Next(); break;
                    case "--cert-password": o.CertPassword = Next(); break;
                    case "--capture":
                        o.Capture = Next().ToLowerInvariant();
                        if (o.Capture is not ("auto" or "dxgi" or "gdi")) throw new ArgumentException("--capture: auto, dxgi или gdi");
                        break;
                    case "-h":
                    case "--help":
                        PrintHelp();
                        return null;
                    default: throw new ArgumentException($"Неизвестный параметр {args[i]}");
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            PrintHelp();
            return null;
        }
        return o;
    }

    static void PrintHelp() => Console.WriteLine("""
        NxLite.Server [параметры]
          --port N         TCP-порт (по умолчанию 4000)
          --bind ADDR      адрес для прослушивания (по умолчанию 0.0.0.0)
          --password P     пароль для подключения
          --quality N      качество JPEG 1..100 (по умолчанию 70)
          --fps N          максимум кадров в секунду (по умолчанию 30)
          --tile N         размер тайла, кратно 8 (по умолчанию 64)
          --cache N        число слотов кэша тайлов (по умолчанию 4096)
          --lossless       PNG вместо JPEG (без потерь, но больше трафика)
          --capture M      auto | dxgi | gdi (по умолчанию auto: DXGI, при ошибке GDI)
          --cert FILE      свой сертификат TLS (.pfx с закрытым ключом)
          --cert-password P  пароль к .pfx
          --no-tls         без шифрования (только для отладки в доверенной сети!)
        """);
}
