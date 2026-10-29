using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// OpenStreetMap 타일 다운로드 및 로컬 디스크 캐시 관리자
    /// </summary>
    public class MapTileService
    {
        private static readonly HttpClient HttpClient = new HttpClient();
        private readonly string _cacheDirectory;
        private readonly ConcurrentDictionary<string, BitmapImage> _memoryCache = new ConcurrentDictionary<string, BitmapImage>();

        static MapTileService()
        {
            HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("MobleTacticalRadar/2.0 (Windows NT 10.0; Win64; x64)");
            HttpClient.Timeout = TimeSpan.FromSeconds(5);
        }

        public MapTileService(string? customCacheDir = null)
        {
            if (!string.IsNullOrEmpty(customCacheDir))
            {
                _cacheDirectory = customCacheDir;
            }
            else
            {
                _cacheDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MapCache");
            }

            if (!Directory.Exists(_cacheDirectory))
            {
                Directory.CreateDirectory(_cacheDirectory);
            }
        }

        public static int WorldToTileX(double lon, int zoom)
        {
            return (int)Math.Floor((lon + 180.0) / 360.0 * (1 << zoom));
        }

        public static int WorldToTileY(double lat, int zoom)
        {
            double latRad = lat * Math.PI / 180.0;
            return (int)Math.Floor((1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * (1 << zoom));
        }

        public static double TileXToWorldLon(int x, int zoom)
        {
            return x / (double)(1 << zoom) * 360.0 - 180.0;
        }

        public static double TileYToWorldLat(int y, int zoom)
        {
            double n = Math.PI - 2.0 * Math.PI * y / (double)(1 << zoom);
            return 180.0 / Math.PI * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));
        }

        public static (double x, double y) LatLngToPixel(double lat, double lng, int zoom)
        {
            double x = (lng + 180.0) / 360.0 * (1 << zoom) * 256.0;
            double latRad = lat * Math.PI / 180.0;
            double y = (1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * (1 << zoom) * 256.0;
            return (x, y);
        }

        public static (double lat, double lng) PixelToLatLng(double px, double py, int zoom)
        {
            double lng = px / (256.0 * (1 << zoom)) * 360.0 - 180.0;
            double n = Math.PI - 2.0 * Math.PI * py / (256.0 * (1 << zoom));
            double lat = 180.0 / Math.PI * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));
            return (lat, lng);
        }

        /// <summary>
        /// 비동기 타일 이미지 로딩 (메모리 -> 로컬 디스크 -> OSM 웹 서버 순서로 확인)
        /// </summary>
        public async Task<BitmapImage?> GetTileAsync(int zoom, int x, int y)
        {
            string key = $"{zoom}_{x}_{y}";
            if (_memoryCache.TryGetValue(key, out var cachedImg))
            {
                return cachedImg;
            }

            string zoomDir = Path.Combine(_cacheDirectory, zoom.ToString(), x.ToString());
            string filePath = Path.Combine(zoomDir, $"{y}.png");

            // 1. 디스크 캐시 확인
            if (File.Exists(filePath))
            {
                try
                {
                    var img = LoadBitmapFromFile(filePath);
                    if (img != null)
                    {
                        _memoryCache[key] = img;
                        return img;
                    }
                }
                catch { }
            }

            // 2. OSM 서버 다운로드
            try
            {
                string url = $"https://tile.openstreetmap.org/{zoom}/{x}/{y}.png";
                byte[] data = await HttpClient.GetByteArrayAsync(url);

                if (!Directory.Exists(zoomDir))
                {
                    Directory.CreateDirectory(zoomDir);
                }
                await File.WriteAllBytesAsync(filePath, data);

                var img = LoadBitmapFromBytes(data);
                if (img != null)
                {
                    _memoryCache[key] = img;
                    return img;
                }
            }
            catch
            {
                // 오프라인이거나 다운로드 실패 시 null 반환 (벡터 그리드로 대체 렌더링)
            }

            return null;
        }

        private BitmapImage? LoadBitmapFromFile(string path)
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(path, UriKind.Absolute);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch
            {
                return null;
            }
        }

        private BitmapImage? LoadBitmapFromBytes(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch
            {
                return null;
            }
        }
    }
}

