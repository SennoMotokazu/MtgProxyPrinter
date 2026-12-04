using MtgProxyPrinterEs.Models;
using Newtonsoft.Json;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace MtgProxyPrinterEs.Services
{
    /// <summary>
    /// Service that handles all communication with the Scryfall API.
    /// Responsibilities: card search, image downloading, deck line parsing, and rate limiting.
    /// API docs: https://scryfall.com/docs/api
    /// </summary>
    public class ScryfallService
    {
        /// <summary>
        /// Shared HttpClient instance. Static to avoid socket exhaustion.
        /// Initialized via a factory method because headers cannot be added
        /// using collection initializer syntax on DefaultRequestHeaders.
        /// </summary>
        private static readonly HttpClient _http = CreateHttpClient();

        /// <summary>
        /// Creates and configures the HttpClient with the required headers.
        /// Scryfall requires a User-Agent header and recommends Accept: application/json.
        /// </summary>
        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                BaseAddress = new Uri("https://api.scryfall.com/")
            };
            client.DefaultRequestHeaders.Add("User-Agent", "MtgProxyPrinter/1.0");
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            return client;
        }

        /// <summary>
        /// Normalizes double-faced card names to the format expected by Scryfall.
        ///
        /// This is primarily intended for split cards and aftermath cards,
        /// where different deck exporters may use "/", "//", or "///"
        /// as separators. All variants are converted to Scryfall's
        /// canonical " // " separator.
        /// </summary>
        private static string NormalizeSplitCardName(string name)
        {
            return Regex.Replace(name.Trim(), @"\s*/+\s*", " // ");
        }

        /// <summary>
        /// Semaphore used to enforce a single concurrent request at a time.
        /// Combined with a minimum delay between requests to respect Scryfall's rate limit.
        /// </summary>
        private readonly SemaphoreSlim _rateLimiter = new(1, 1);
        private DateTime _lastRequest = DateTime.MinValue;

        // The minimum delay time often causes TooManyRequests error, so delay it a little longer.
        private const int DelayMsGeneral = 120; // Scryfall recommends max 10 requests/second. 
        private const int DelayMsSearch = 600; // Scryfall recommends max 2 requests/second

        /// <summary>
        /// Ensures a minimum delay of 100ms between API requests.
        /// Uses a semaphore to prevent concurrent requests from bypassing the delay.
        /// </summary>
        private async Task<HttpResponseMessage> GetGeneralAsync(string url)
        {
            await _rateLimiter.WaitAsync();
            try
            {
                var elapsed = (DateTime.Now - _lastRequest).TotalMilliseconds;
                if (elapsed < DelayMsGeneral)
                {
                    await Task.Delay(DelayMsGeneral - (int)elapsed);
                }
                var response =await _http.GetAsync(url);
                _lastRequest = DateTime.Now;
                return response;
            }
            finally
            {
                _rateLimiter.Release();
            }
        }

        /// <summary>
        /// Ensures a minimum delay of 500ms between search API requests.
        /// Use this:
        /// - /cards/search
        /// - /cards/named
        /// - /cards/random
        /// - /cards/collection
        /// </summary>
       private async Task<HttpResponseMessage> GetSearchAsync(string url)
        {
            await _rateLimiter.WaitAsync();
            try
            {
                var elapsed = (DateTime.Now - _lastRequest).TotalMilliseconds;
                if (elapsed < DelayMsSearch)
                {
                    await Task.Delay(DelayMsSearch - (int)elapsed);
                }
                var response = await _http.GetAsync(url);
                _lastRequest = DateTime.Now;
                return response;
            }
            finally
            {
                _rateLimiter.Release();
            }
        }

        /// <summary>
        /// Searches for a card using a three-step fallback strategy:
        /// 1. Search by name in the preferred language.
        /// 2. If not found, fall back to English.
        /// 3. If still not found and set+number are provided, fetch the exact printing.
        /// </summary>
        /// <param name="name">Card name to search for.</param>
        /// <param name="setCode">Optional set code (e.g. "M21").</param>
        /// <param name="collectorNumber">Optional collector number (e.g. "152").</param>
        /// <param name="preferredLanguage">Preferred language code (e.g. "es", "en").</param>
        public async Task<ScryfallCard?> SearchCardAsync(
            string name,
            string? setCode = null,
            string? collectorNumber = null,
            string preferredLanguage = "en")
        {
            // Step 1: Try preferred language
            var preferred = await SearchByNameAndLangAsync(name, preferredLanguage);
            if (preferred != null) return preferred;

            // Step 2: Fall back to English if preferred language failed
            if (preferredLanguage != "en")
            {
                var en = await SearchByNameAndLangAsync(name, "en");
                if (en != null) return en;
            }

            // Step 3: Last resort — fetch exact printing by set + collector number
            if (!string.IsNullOrEmpty(setCode) && !string.IsNullOrEmpty(collectorNumber))
            {
                var exact = await GetCardBySetAndNumberAsync(setCode, collectorNumber);
                if (exact != null) return exact;
            }

            return null;
        }

        /// <summary>
        /// Searches Scryfall for an exact card name in a specific language.
        /// Uses the "!" prefix for exact name matching to avoid partial matches.
        /// Returns the first result or null if not found.
        /// 
        /// [fix] The unexpected result occurs when a preparation card is found first
        /// example "Emeritus of Conflict" found by "Lightning Bolt".
        /// Added FirstOrDefault predicate to check the card name
        /// </summary>
        private async Task<ScryfallCard?> SearchByNameAndLangAsync(string name, string lang)
        {
            try
            {
                var normalized = NormalizeSplitCardName(name);
                var query = Uri.EscapeDataString($"!\"{normalized}\" lang:{lang}");
                var response = await GetSearchAsync($"cards/search?q={query}");
                if (!response.IsSuccessStatusCode) return null;

                var json = await response.Content.ReadAsStringAsync();
                var result = JsonConvert.DeserializeObject<ScryfallSearchResult>(json);
                var cards = result?.Data;
                if (cards == null) return null;
                // Exact match with full card name (primary)
                var exactMatch = cards.FirstOrDefault(
                    x => x.Name.Equals(
                        normalized,
                        StringComparison.OrdinalIgnoreCase
                    )
                );
                if (exactMatch != null)
                {
                    return exactMatch;
                }

                // Fallback to match with face name
                return cards.FirstOrDefault(
                    x => x.CardFaces?.Any(
                        f => f.Name.Equals(
                            normalized,
                            StringComparison.OrdinalIgnoreCase
                        )
                    ) == true
                );
            }
            catch { return null; }
        }

        /// <summary>
        /// Fetches a specific card printing directly by set code and collector number.
        /// Used as a last resort when name search fails but set info is available.
        /// </summary>
        private async Task<ScryfallCard?> GetCardBySetAndNumberAsync(string set, string number)
        {
            try
            {
                var response = await GetGeneralAsync($"cards/{set.ToLower()}/{number}");
                if (!response.IsSuccessStatusCode) return null;

                var json = await response.Content.ReadAsStringAsync();
                return JsonConvert.DeserializeObject<ScryfallCard>(json);
            }
            catch { return null; }
        }

        /// <summary>
        /// Fetches all available printings of a card across all sets and languages.
        /// Only returns printings that have a valid image URL.
        /// 
        /// [fix] Does not re-search by card name
        /// because the caller already has baseCard (entry.SelectedPrint).
        /// </summary>
        /// <param name="baseCard">Selected Card.</param>
        public async Task<List<ScryfallCard>> GetAllPrintsAsync(ScryfallCard baseCard)
        {
            var allPrints = new List<ScryfallCard>();
            try
            {
                if (baseCard.PrintsSearchUri == null) return allPrints;
                // Fetch all printings including multilingual versions
                var printsResponse = await GetSearchAsync(baseCard.PrintsSearchUri + "&include_multilingual=true");
                if (!printsResponse.IsSuccessStatusCode) return allPrints;

                var printsJson = await printsResponse.Content.ReadAsStringAsync();
                var printsResult = JsonConvert.DeserializeObject<ScryfallSearchResult>(printsJson);

                // Only keep printings that have a usable image
                if (printsResult?.Data != null)
                    allPrints.AddRange(printsResult.Data.Where(c => c.GetImageUrl() != null));
            }
            catch { }

            return allPrints;
        }

        /// <summary>
        /// Downloads an image from a URL and returns the raw bytes.
        /// Returns null if the download fails for any reason.
        /// This request needs no rate limit.
        /// </summary>
        public async Task<byte[]?> DownloadImageAsync(string url)
        {
            try
            {
                return await _http.GetByteArrayAsync(url);
            }
            catch { return null; }
        }

        /// <summary>
        /// Parses a single line from a deck list into a DeckEntry.
        /// Supports two formats:
        ///   With quantity:    "4 Lightning Bolt (M21) 152"  or  "4 Lightning Bolt"
        ///   Without quantity: "Lightning Bolt (M21) 152"    or  "Lightning Bolt"
        /// Lines starting with "//" or "#" are treated as comments and ignored.
        /// Returns null for empty lines, comments, or lines that cannot be parsed.
        /// </summary>
        public static DeckEntry? ParseDeckLine(string line)
        {
            line = line.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("//") || line.StartsWith("#"))
                return null;

            // Pattern 1: line starts with a number (quantity included)
            // Captures: (quantity) (card name) optional[(set) (collector number)]
            var matchWithQuantity = System.Text.RegularExpressions.Regex.Match(
                line,
                @"^(\d+)\s+(.+?)(?:\s+\(([A-Za-z0-9]+)\)\s+(\S+))?\s*$"
            );

            if (matchWithQuantity.Success)
                return new DeckEntry
                {
                    Quantity = int.Parse(matchWithQuantity.Groups[1].Value),
                    CardName = matchWithQuantity.Groups[2].Value.Trim(),
                    SetCode = matchWithQuantity.Groups[3].Success ? matchWithQuantity.Groups[3].Value : null,
                    CollectorNumber = matchWithQuantity.Groups[4].Success ? matchWithQuantity.Groups[4].Value : null
                };

            // Pattern 2: no quantity prefix, assume 1 copy
            // Captures: (card name) optional[(set) (collector number)]
            var matchWithoutQuantity = System.Text.RegularExpressions.Regex.Match(
                line,
                @"^(.+?)(?:\s+\(([A-Za-z0-9]+)\)\s+(\S+))?\s*$"
            );

            if (matchWithoutQuantity.Success)
                return new DeckEntry
                {
                    Quantity = 1,
                    CardName = matchWithoutQuantity.Groups[1].Value.Trim(),
                    SetCode = matchWithoutQuantity.Groups[2].Success ? matchWithoutQuantity.Groups[2].Value : null,
                    CollectorNumber = matchWithoutQuantity.Groups[3].Success ? matchWithoutQuantity.Groups[3].Value : null
                };

            return null;
        }
    }
}