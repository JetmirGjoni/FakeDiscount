using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using FakeDiscountDetector.Core.Entities;
using FakeDiscountDetector.Core.Interfaces;
using FakeDiscountDetector.Core.Configurations;
using PuppeteerSharp;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FakeDiscountDetector.Infrastructure.Scraping
{
    public class GenericConfigurableScraper : IScraper
    {
        private readonly ScraperConfig _config;

        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        // Filled in by ScrapeAsync, for logging and testing.
        public int LastPagesVisited { get; private set; }
        public string LastStopReason { get; private set; } = string.Empty;

        private static readonly SemaphoreSlim BrowserDownloadLock = new(1, 1);
        private static string? _downloadedExecutable;

        /// <summary>
        /// A Chrome/Chromium already installed on the machine (Scraping:ChromiumPath). When set,
        /// nothing is downloaded. Needed on ARM Linux, where no Chrome download exists.
        /// </summary>
        public static string? BrowserExecutablePath { get; set; }

        /// <summary>Where Chrome is downloaded when no executable is configured.</summary>
        public static string? BrowserDownloadDir { get; set; }

        /// <summary>Echo the pages' own console messages to stdout (noisy; off by default).</summary>
        public static bool LogBrowserConsole { get; set; }

        // Cancelled when the task runs out of time or the app stops; the browser is then killed.
        private CancellationToken _ct;

        public GenericConfigurableScraper(ScraperConfig config)
        {
            _config = config;
        }

        // Downloading Chromium is slow; do it once per process, not once per scrape task.
        /// <summary>Downloads Chrome now (if needed) so the first scraping task's time limit isn't spent on it.</summary>
        public static Task PrepareBrowserAsync() => EnsureBrowserAsync();

        private static async Task<string> EnsureBrowserAsync()
        {
            if (!string.IsNullOrEmpty(BrowserExecutablePath)) return BrowserExecutablePath;
            if (_downloadedExecutable != null) return _downloadedExecutable;
            await BrowserDownloadLock.WaitAsync();
            try
            {
                if (_downloadedExecutable == null)
                {
                    var fetcher = string.IsNullOrEmpty(BrowserDownloadDir)
                        ? new BrowserFetcher()
                        : new BrowserFetcher(new BrowserFetcherOptions { Path = BrowserDownloadDir });
                    var installed = await fetcher.DownloadAsync();
                    _downloadedExecutable = installed.GetExecutablePath();
                }
                return _downloadedExecutable;
            }
            finally
            {
                BrowserDownloadLock.Release();
            }
        }

        private async Task<IBrowser> LaunchBrowserAsync()
        {
            var executable = await EnsureBrowserAsync();
            return await Puppeteer.LaunchAsync(new LaunchOptions
            {
                Headless = true,
                ExecutablePath = executable,
                Args = new[]
                {
                    "--no-sandbox", "--disable-setuid-sandbox",
                    // VMs and containers often have a tiny /dev/shm, which makes Chrome tabs crash.
                    "--disable-dev-shm-usage",
                    "--disable-gpu",
                }
            });
        }

        // After cancellation the pagination loops stop at their next step and read what is on the
        // page; the browser is only killed if that hasn't finished within this time (a hung call).
        private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(45);

        /// <summary>
        /// When the task is cancelled, kills the browser after <see cref="KillGrace"/> unless the scrape
        /// finished first. Any Puppeteer call still waiting then fails at once, so a hung page cannot
        /// block the worker. Dispose the result once the browser is no longer used.
        /// </summary>
        private CancellationTokenRegistration KillOnCancel(IBrowser browser)
        {
            var reg = _ct.Register(() => _ = Task.Delay(KillGrace).ContinueWith(_ =>
            {
                try { if (!browser.IsClosed) browser.Process?.Kill(entireProcessTree: true); } catch { /* already gone */ }
            }));
            return reg;
        }

        private static async Task<IPage> NewPageAsync(IBrowser browser)
        {
            var page = await browser.NewPageAsync();
            await page.SetUserAgentAsync(UserAgent);
            // The default 800x600 viewport makes some stores switch to their mobile layout.
            await page.SetViewportAsync(new ViewPortOptions { Width = 1366, Height = 900 });
            return page;
        }

        public async Task<List<string>> DiscoverCategoriesAsync(CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_config.CategorySelector)) return new List<string>();
            _ct = cancellationToken;

            await using var browser = await LaunchBrowserAsync();
            using var kill = KillOnCancel(browser);
            await using var page = await NewPageAsync(browser);

            try
            {
                Console.WriteLine($"[{_config.Name}] Discovering categories from {_config.BaseUrl}");
                await page.GoToAsync(_config.BaseUrl, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }, Timeout = 60000 });

                // Menus are often rendered by script after DOMContentLoaded: wait for them to appear.
                try { await page.WaitForSelectorAsync(_config.CategorySelector, new WaitForSelectorOptions { Timeout = _config.PageTimeoutMs }); }
                catch (WaitTaskTimeoutException) { Console.WriteLine($"[{_config.Name}] CategorySelector '{_config.CategorySelector}' not found after {_config.PageTimeoutMs} ms."); }
                await Task.Delay(3000, _ct);

                var links = await page.EvaluateFunctionAsync<string[]>(@"(selector) => {
                    const elements = Array.from(document.querySelectorAll(selector));
                    return elements
                        .map(el => el.href)
                        .filter(href => href && href.startsWith('http'));
                }", _config.CategorySelector);

                var baseHost = HostWithoutWww(_config.BaseUrl);
                var include = string.IsNullOrEmpty(_config.CategoryIncludePattern) ? null : new Regex(_config.CategoryIncludePattern, RegexOptions.IgnoreCase);
                var exclude = string.IsNullOrEmpty(_config.CategoryExcludePattern) ? null : new Regex(_config.CategoryExcludePattern, RegexOptions.IgnoreCase);

                var uniqueLinks = links
                    .Select(StripFragment)
                    .Where(u => HostWithoutWww(u) == baseHost)          // menus also link to socials, blogs etc.
                    .Where(u => u.TrimEnd('/') != _config.BaseUrl.TrimEnd('/'))
                    .Where(u => include == null || include.IsMatch(u))
                    .Where(u => exclude == null || !exclude.IsMatch(u))
                    .Distinct()
                    .ToList();

                Console.WriteLine($"[{_config.Name}] Discovered {uniqueLinks.Count} unique categories ({links.Length} links matched the selector).");
                return uniqueLinks;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_config.Name}] Error discovering categories: {ex.Message}");
                return new List<string>();
            }
        }

        public Task<List<Product>> ScrapeAsync() => ScrapeAsync(CancellationToken.None);

        public async Task<List<Product>> ScrapeAsync(CancellationToken cancellationToken)
        {
            var products = new List<Product>();
            var seenUrls = new HashSet<string>();
            LastPagesVisited = 0;
            LastStopReason = string.Empty;
            _ct = cancellationToken;

            await using var browser = await LaunchBrowserAsync();
            using var kill = KillOnCancel(browser);
            await using var page = await NewPageAsync(browser);

            await page.SetRequestInterceptionAsync(true);
            if (LogBrowserConsole)
            {
                page.Console += (sender, e) =>
                {
                    Console.WriteLine($"[Browser Console] {e.Message.Text}");
                };
            }

            page.Request += (sender, e) =>
            {
                if (e.Request.ResourceType == ResourceType.Image ||
                    e.Request.ResourceType == ResourceType.Font)
                {
                    e.Request.AbortAsync();
                }
                else
                {
                    e.Request.ContinueAsync();
                }
            };

            try
            {
                var url = _config.TargetUrl ?? _config.BaseUrl;
                Console.WriteLine($"[{_config.Name}] Starting scrape of {url}");
                await page.GoToAsync(url, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }, Timeout = 60000 });

                if (!await WaitForListingAsync(page))
                {
                    LastPagesVisited = 1;
                    StopPagination($"no items matching '{_config.ItemSelector}' on the first page (timeout)");
                }
                else
                {
                    switch (_config.PaginationType)
                    {
                        case "NextPageLink" when !string.IsNullOrEmpty(_config.PaginationSelector):
                            await PaginateNextLinkAsync(page, products, seenUrls);
                            break;
                        case "LoadMoreButton" when !string.IsNullOrEmpty(_config.PaginationSelector):
                            await PaginateLoadMoreAsync(page, products, seenUrls);
                            break;
                        case "InfiniteScroll":
                            await PaginateInfiniteScrollAsync(page, products, seenUrls);
                            break;
                        default:
                            LastPagesVisited = 1;
                            await ExtractPageProducts(page, products, seenUrls);
                            StopPagination("pagination not configured");
                            break;
                    }
                }

                Console.WriteLine($"[{_config.Name}] Scraping completed. Pages visited: {LastPagesVisited}. Total products extracted: {products.Count}");
            }
            catch (Exception ex)
            {
                if (_ct.IsCancellationRequested)
                {
                    StopPagination("task cancelled (time limit or shutdown)");
                    return products;
                }
                if (string.IsNullOrEmpty(LastStopReason)) StopPagination($"error: {ex.Message}");
                Console.WriteLine($"[{_config.Name}] Error scraping: {ex.Message}");
                try
                {
                    var screenshotPath = Path.Combine(Path.GetTempPath(), $"fakediscount_debug_{_config.Name}.png");
                    await page.ScreenshotAsync(screenshotPath);
                    Console.WriteLine($"[{_config.Name}] Saved debug screenshot to {screenshotPath}");
                }
                catch { }
            }

            return products;
        }

        private int PageCap => _config.MaxPages > 0 ? _config.MaxPages : int.MaxValue;

        private void StopPagination(string reason)
        {
            LastStopReason = reason;
            Console.WriteLine($"[{_config.Name}] Pagination stopped after {LastPagesVisited} page(s): {reason}. ({_config.TargetUrl ?? _config.BaseUrl})");
        }

        // Classic pagination: extract, find the next link, follow it, repeat until there is none.
        private async Task PaginateNextLinkAsync(IPage page, List<Product> products, HashSet<string> seenUrls)
        {
            var visited = new HashSet<string> { StripFragment(page.Url) };
            int pageNo = 1;

            while (true)
            {
                if (_ct.IsCancellationRequested) { StopPagination("task cancelled (time limit or shutdown)"); return; }
                LastPagesVisited = pageNo;
                int added = await ExtractPageProducts(page, products, seenUrls);
                Console.WriteLine($"[{_config.Name}] Page {pageNo}: {added} new products ({products.Count} total).");

                if (pageNo > 1 && added == 0) { StopPagination($"page {pageNo} had no new products"); return; }
                if (pageNo >= PageCap) { StopPagination($"cap reached (MaxPages={_config.MaxPages})"); return; }

                var next = await GetControlInfoAsync(page);
                if (next == null) { StopPagination("no next link"); return; }
                if (next.Disabled) { StopPagination("next link disabled"); return; }

                await Task.Delay(_config.PageDelayMs);

                if (IsFollowableHref(next.Href))
                {
                    // Following the href works for normal links and for AJAX links that also have a
                    // real href (e.g. ButonKS's cm-ajax links), without depending on a navigation event.
                    var target = StripFragment(next.Href!);
                    if (visited.Contains(target)) { StopPagination($"next link points to an already visited URL ({target})"); return; }
                    try
                    {
                        await page.GoToAsync(next.Href, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.DOMContentLoaded }, Timeout = Math.Max(_config.PageTimeoutMs, 60000) });
                    }
                    catch (Exception ex) when (ex is TimeoutException or NavigationException)
                    {
                        StopPagination($"timeout/error loading page {pageNo + 1} ({ex.Message})");
                        return;
                    }
                }
                else
                {
                    // No usable href: click it and wait for the product list (or the URL) to change.
                    var before = await GetListSignatureAsync(page);
                    await ClickControlAsync(page);
                    if (!await WaitForAsync(async () => (await GetListSignatureAsync(page)) != before))
                    {
                        StopPagination($"timeout: product list did not change after clicking next (page {pageNo})");
                        return;
                    }
                }

                visited.Add(StripFragment(page.Url));
                if (!await WaitForListingAsync(page))
                {
                    LastPagesVisited = pageNo + 1;
                    StopPagination($"timeout waiting for items on page {pageNo + 1}");
                    return;
                }
                pageNo++;
            }
        }

        // "Load more" button: click until the button is gone or a click stops adding items.
        private async Task PaginateLoadMoreAsync(IPage page, List<Product> products, HashSet<string> seenUrls)
        {
            int batches = 1;
            LastPagesVisited = 1;

            while (true)
            {
                if (_ct.IsCancellationRequested) { StopPagination("task cancelled (time limit or shutdown)"); break; }
                if (batches >= PageCap) { StopPagination($"cap reached (MaxPages={_config.MaxPages})"); break; }

                var btn = await GetControlInfoAsync(page);
                int before = await CountItemsAsync(page);

                if (btn != null && btn.Visible && !btn.Disabled)
                {
                    await ClickControlAsync(page);
                    if (!await WaitForAsync(async () => await CountItemsAsync(page) > before))
                    {
                        StopPagination($"load-more click did not add items (count stayed at {before}; timeout)");
                        break;
                    }
                }
                else
                {
                    // Some stores (e.g. Gjirafa50) hide the button after the first click and switch to
                    // infinite scroll. So without a usable button, try scrolling before concluding we're done.
                    await page.EvaluateExpressionAsync("window.scrollTo(0, document.documentElement.scrollHeight)");
                    if (!await WaitForAsync(async () => await CountItemsAsync(page) > before))
                    {
                        StopPagination(btn == null
                            ? $"no load-more button, and scrolling added no items (count {before})"
                            : $"load-more button hidden or disabled, and scrolling added no items (count {before})");
                        break;
                    }
                }

                batches++;
                LastPagesVisited = batches;
                Console.WriteLine($"[{_config.Name}] Load more #{batches - 1}: {await CountItemsAsync(page)} items on page.");
                await Task.Delay(_config.PageDelayMs);
            }

            int added = await ExtractPageProducts(page, products, seenUrls);
            Console.WriteLine($"[{_config.Name}] Extracted {added} products after {batches} batch(es).");
        }

        // Infinite scroll: scroll to the bottom until the item count stops growing.
        private async Task PaginateInfiniteScrollAsync(IPage page, List<Product> products, HashSet<string> seenUrls)
        {
            int batches = 1;
            int stalls = 0;
            LastPagesVisited = 1;

            while (true)
            {
                if (_ct.IsCancellationRequested) { StopPagination("task cancelled (time limit or shutdown)"); break; }
                // Extract as we go, in case the list is virtualised and drops items scrolled past.
                await ExtractPageProducts(page, products, seenUrls);
                if (batches >= PageCap) { StopPagination($"cap reached (MaxPages={_config.MaxPages})"); break; }

                var before = await GetListSignatureAsync(page);
                int countBefore = await CountItemsAsync(page);
                // Lists that load on an IntersectionObserver need their sentinel element to actually be
                // in view; jumping straight to the bottom of a long footer can skip past it. So scroll
                // the sentinel (PaginationSelector) into view when there is one, else the last item,
                // and only then fall back to the bottom of the page.
                await page.EvaluateFunctionAsync(@"async (itemSelector, sentinelSelector) => {
                    const sentinel = sentinelSelector ? document.querySelector(sentinelSelector) : null;
                    if (sentinel) { sentinel.scrollIntoView({ block: 'center' }); return; }
                    const items = document.querySelectorAll(itemSelector);
                    if (items.length) items[items.length - 1].scrollIntoView({ block: 'end' });
                    await new Promise(r => setTimeout(r, 300));
                    window.scrollTo(0, document.documentElement.scrollHeight);
                }", _config.ItemSelector, _config.PaginationSelector);

                if (await WaitForAsync(async () => (await GetListSignatureAsync(page)) != before))
                {
                    stalls = 0;
                    batches++;
                    LastPagesVisited = batches;
                    Console.WriteLine($"[{_config.Name}] Scroll #{batches - 1}: {await CountItemsAsync(page)} items on page ({products.Count} extracted).");
                    await Task.Delay(_config.PageDelayMs);
                    continue;
                }

                // Nudge once before giving up: some observers only fire on a fresh scroll event.
                if (++stalls >= 2) { StopPagination($"item count stopped growing at {countBefore}"); break; }
                await page.EvaluateExpressionAsync("window.scrollBy(0, -800)");
                await Task.Delay(1000);
            }

            await ExtractPageProducts(page, products, seenUrls);
        }

        private record ControlInfo(string? Href, bool Disabled, bool Visible);

        private async Task<ControlInfo?> GetControlInfoAsync(IPage page)
        {
            var json = await page.EvaluateFunctionAsync<string?>(@"(selector) => {
                const el = document.querySelector(selector);
                if (!el) return null;
                // Exact class token: Tailwind classes such as 'disabled:opacity-50' must not count.
                const hasDisabledClass = (e) => !!e && !!e.classList && e.classList.contains('disabled');
                const holder = el.closest('li, .page-item');
                const disabled = !!el.disabled
                    || el.getAttribute('aria-disabled') === 'true'
                    || hasDisabledClass(el)
                    || hasDisabledClass(holder);
                const style = getComputedStyle(el);
                const visible = el.getClientRects().length > 0 && style.visibility !== 'hidden' && style.display !== 'none';
                // An empty href or a '#...' href resolves to the current page: that is a script-driven link, not a URL to follow.
                const rawHref = el.tagName === 'A' ? (el.getAttribute('href') || '').trim() : '';
                const followable = rawHref !== '' && !rawHref.startsWith('#') && !rawHref.toLowerCase().startsWith('javascript:');
                return JSON.stringify({ Href: followable ? el.href : null, Disabled: disabled, Visible: visible });
            }", _config.PaginationSelector);
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<ControlInfo>(json);
        }

        private Task ClickControlAsync(IPage page) =>
            page.EvaluateFunctionAsync(@"(selector) => {
                const el = document.querySelector(selector);
                if (!el) return;
                el.scrollIntoView({ block: 'center' });
                el.click();
            }", _config.PaginationSelector);

        private async Task<int> CountItemsAsync(IPage page)
        {
            try { return await page.EvaluateFunctionAsync<int>("(s) => document.querySelectorAll(s).length", _config.ItemSelector); }
            catch (PuppeteerException) { return -1; } // page is mid-navigation
        }

        // URL + item count + first and last item text: changes whenever the visible list does.
        private async Task<string> GetListSignatureAsync(IPage page)
        {
            try
            {
                return await page.EvaluateFunctionAsync<string>(@"(s) => {
                    const items = document.querySelectorAll(s);
                    const key = (el) => el ? ((el.querySelector('a') || {}).href || el.textContent.trim().slice(0, 80)) : '';
                    return location.href + '|' + items.length + '|' + key(items[0]) + '|' + key(items[items.length - 1]);
                }", _config.ItemSelector);
            }
            catch (PuppeteerException) { return "navigating"; }
        }

        // Polls a condition until it holds or PageTimeoutMs elapses.
        private async Task<bool> WaitForAsync(Func<Task<bool>> condition)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(_config.PageTimeoutMs);
            while (DateTime.UtcNow < deadline && !_ct.IsCancellationRequested)
            {
                await Task.Delay(500);
                if (await condition()) return true;
            }
            return false;
        }

        private async Task<bool> WaitForListingAsync(IPage page)
        {
            if (!string.IsNullOrEmpty(_config.WaitSelector))
            {
                try { await page.WaitForSelectorAsync(_config.WaitSelector, new WaitForSelectorOptions { Timeout = _config.PageTimeoutMs }); }
                catch (WaitTaskTimeoutException) { Console.WriteLine($"[{_config.Name}] WaitSelector '{_config.WaitSelector}' not found; continuing."); }
            }
            try
            {
                await page.WaitForSelectorAsync(_config.ItemSelector, new WaitForSelectorOptions { Timeout = _config.PageTimeoutMs });
                await Task.Delay(1500); // let prices and lazy content render
                return true;
            }
            catch (WaitTaskTimeoutException)
            {
                return false;
            }
        }

        private static bool IsFollowableHref(string? href) =>
            !string.IsNullOrEmpty(href) && href.StartsWith("http", StringComparison.OrdinalIgnoreCase);

        private static string StripFragment(string url)
        {
            int i = url.IndexOf('#');
            return i >= 0 ? url[..i] : url;
        }

        private static string HostWithoutWww(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;
            var host = uri.Host.ToLowerInvariant();
            return host.StartsWith("www.") ? host[4..] : host;
        }

        // Returns how many products were new (not seen before in this scrape).
        private async Task<int> ExtractPageProducts(IPage page, List<Product> products, HashSet<string> seenUrls)
        {
            try
            {
                var json = await page.EvaluateFunctionAsync<string>(@"(config) => {
                    const getItem = (obj, key) => obj[key] || obj[key.charAt(0).toLowerCase() + key.slice(1)];
                    const itemSelector = getItem(config, 'ItemSelector');
                    const nameSelector = getItem(config, 'NameSelector');
                    const priceSelector = getItem(config, 'PriceSelector');
                    const oldPriceSelector = getItem(config, 'OldPriceSelector');
                    const imageSelector = getItem(config, 'ImageSelector');

                    // 'A || B' means: use A if the item has it, else B (e.g. a sale price, else the regular price).
                    const imageUrlOf = (el) => {
                        const img = el.tagName === 'IMG' ? el : (el.querySelector('img') || el);
                        const lazy = img.getAttribute('data-src') || img.getAttribute('data-lazy-src') || img.getAttribute('data-original');
                        const src = img.currentSrc || img.src || '';
                        const placeholder = !src || src.startsWith('data:') || /blank|placeholder|loading|spacer/i.test(src);
                        const url = (lazy && placeholder) ? new URL(lazy, location.href).href : (src || (lazy ? new URL(lazy, location.href).href : ''));
                        return url.startsWith('http') ? url : '';
                    };

                    const pick = (item, sel) => {
                        if (!sel) return null;
                        for (const s of sel.split('||')) {
                            const el = item.querySelector(s.trim());
                            if (el) return el;
                        }
                        return null;
                    };

                    const items = Array.from(document.querySelectorAll(itemSelector));
                    let missing = 0;

                    const data = items.map((item, index) => {
                        const nameEl = pick(item, nameSelector);
                        const priceEl = pick(item, priceSelector);
                        const oldPriceEl = pick(item, oldPriceSelector);
                        const imgEl = pick(item, imageSelector);

                        if (!nameEl || !priceEl) { missing++; return null; }

                        return {
                            Name: nameEl.textContent.trim(),
                            Url: nameEl.tagName === 'A' ? nameEl.href : (nameEl.closest('a')?.href || item.querySelector('a')?.href || ''),
                            Price: priceEl.textContent.trim(),
                            OldPrice: oldPriceEl ? oldPriceEl.textContent.trim() : '',
                            // Lazy-loaded images keep the real link in data-src until scrolled into view.
                            ImageUrl: imgEl ? imageUrlOf(imgEl) : ''
                        };
                    }).filter(x => x !== null);
                    if (missing > 0) console.log(`[Browser] ${missing} of ${items.length} items had no name or price element`);
                    return JSON.stringify(data);
                }", _config);

                if (string.IsNullOrEmpty(json)) return 0;

                var productData = JsonSerializer.Deserialize<List<ProductDto>>(json);
                int addedCount = 0;
                if (productData != null)
                {
                    foreach (var dto in productData)
                    {
                        var product = MapToProduct(dto);
                        if (product != null && seenUrls.Add(product.Url))
                        {
                            products.Add(product);
                            addedCount++;
                        }
                    }
                }
                return addedCount;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{_config.Name}] Extraction error: {ex.Message}");
                return 0;
            }
        }

        private Product? MapToProduct(ProductDto dto)
        {
            // A product without its own URL can't be tracked: Url is the unique key in the DB.
            if (string.IsNullOrEmpty(dto.Name) || string.IsNullOrEmpty(dto.Price) || string.IsNullOrEmpty(dto.Url)) return null;

            var price = ParsePrice(dto.Price, _config.PriceCulture);
            if (price == null) return null;
            price *= _config.PriceMultiplier;

            decimal? originalPrice = null;
            if (!string.IsNullOrEmpty(dto.OldPrice))
            {
                var op = ParsePrice(dto.OldPrice, string.IsNullOrEmpty(_config.OldPriceCulture) ? _config.PriceCulture : _config.OldPriceCulture);
                if (op.HasValue)
                    originalPrice = op.Value * _config.OldPriceMultiplier;
            }

            var productUrl = dto.Url ?? "";
            if (!string.IsNullOrEmpty(productUrl) && !productUrl.StartsWith("http"))
            {
                var uri = new Uri(_config.TargetUrl ?? _config.BaseUrl);
                var baseDomain = $"{uri.Scheme}://{uri.Host}";
                productUrl = baseDomain + (productUrl.StartsWith("/") ? "" : "/") + productUrl;
            }

            return new Product
            {
                Name = dto.Name,
                Url = productUrl,
                ImageUrl = dto.ImageUrl ?? string.Empty,
                StoreName = _config.Name,
                Source = _config.TargetUrl ?? _config.BaseUrl,
                PriceHistory = new List<PriceRecord>
                {
                    new PriceRecord
                    {
                        Price = price.Value,
                        OriginalPrice = originalPrice,
                        Timestamp = DateTime.UtcNow
                    }
                }
            };
        }

        private decimal? ParsePrice(string input, string? priceCulture)
        {
            if (string.IsNullOrEmpty(input)) return null;

            // Remove non-numeric chars except delimiters
            var cleaned = new string(input.Where(c => char.IsDigit(c) || c == '.' || c == ',' || c == '-').ToArray());
            if (string.IsNullOrEmpty(cleaned)) return null;

            // Use configured culture if available
            if (!string.IsNullOrEmpty(priceCulture))
            {
                try
                {
                    var culture = System.Globalization.CultureInfo.GetCultureInfo(priceCulture);
                    if (decimal.TryParse(cleaned, System.Globalization.NumberStyles.Any, culture, out var result))
                    {
                        return result;
                    }
                    Console.WriteLine($"[{_config.Name}] Failed to parse '{cleaned}' with culture '{priceCulture}'");
                    return null;
                }
                catch (System.Globalization.CultureNotFoundException)
                {
                    Console.WriteLine($"[{_config.Name}] Invalid culture '{priceCulture}'. Falling back to heuristics.");
                }
            }

            // Fallback to heuristics (existing logic)
            int lastDot = cleaned.LastIndexOf('.');
            int lastComma = cleaned.LastIndexOf(',');

            string heuristicCleaned = cleaned;

            if (lastDot > lastComma) // Format looks like 1.23 or 1,234.56 or 1.234
            {
                // Heuristic: If exactly 3 digits follow the dot, it's likely a thousands separator (e.g. 2.699)
                if (cleaned.Length - lastDot - 1 == 3)
                {
                    heuristicCleaned = cleaned.Replace(".", "").Replace(",", "");
                }
                else
                {
                    heuristicCleaned = cleaned.Replace(",", "");
                }
            }
            else if (lastComma > lastDot) // Format looks like 1,23 or 1.234,56 or 1,234
            {
                // Heuristic: If exactly 3 digits follow the comma, it's likely a thousands separator (e.g. 1,234)
                if (cleaned.Length - lastComma - 1 == 3)
                {
                    heuristicCleaned = cleaned.Replace(",", "").Replace(".", "");
                }
                else
                {
                    heuristicCleaned = cleaned.Replace(".", "").Replace(",", ".");
                }
            }

            if (decimal.TryParse(heuristicCleaned, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var finalPrice))
            {
                return finalPrice;
            }

            return null;
        }

        private class ProductDto
        {
            public string? Name { get; set; }
            public string? Url { get; set; }
            public string? Price { get; set; }
            public string? OldPrice { get; set; }
            public string? ImageUrl { get; set; }
        }
    }
}
