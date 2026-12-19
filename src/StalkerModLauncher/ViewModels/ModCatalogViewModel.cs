using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;
using StalkerModLauncher.Infrastructure;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;

namespace StalkerModLauncher.ViewModels;

public sealed class ModCatalogViewModel : ObservableObject, IDisposable
{
    private readonly ApProCatalogService _catalogService;
    private readonly List<ModCatalogItemViewModel> _allItems = new();
    private LoadSession? _currentSession;
    private ApProCatalogCategory _selectedCategory = ApProCatalogCategory.ShadowOfChernobyl;
    private bool _isLoading;
    private bool _isLoadingMore;
    private bool _isSearchLoadingAll;
    private bool _hasMorePages;
    private int _nextPageNumber = 1;
    private int _totalPageCount = 1;
    private int _loadGeneration;
    private string _searchQuery = string.Empty;
    private string _statusText = string.Empty;
    private string? _loadError;
    private bool _isDisposed;

    public ModCatalogViewModel(ApProCatalogService catalogService)
    {
        _catalogService = catalogService;
    }

    public ObservableCollection<ModCatalogItemViewModel> Items { get; } = new();

    public ApProCatalogCategory SelectedCategory
    {
        get => _selectedCategory;
        private set
        {
            if (SetProperty(ref _selectedCategory, value))
            {
                OnPropertyChanged(nameof(CategoryTitle));
            }
        }
    }

    public string CategoryTitle => ApProCatalogService.GetCategoryTitle(SelectedCategory);

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                ApplyFilter();
                _ = EnsureAllPagesLoadedForSearchAsync();
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public bool IsLoadingMore
    {
        get => _isLoadingMore;
        private set => SetProperty(ref _isLoadingMore, value);
    }

    public bool HasMorePages
    {
        get => _hasMorePages;
        private set => SetProperty(ref _hasMorePages, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string CatalogProgressText
    {
        get
        {
            if (IsLoading)
            {
                return string.Empty;
            }

            var loaded = _allItems.Count;
            if (loaded == 0)
            {
                return string.Empty;
            }

            var shown = Items.Count;
            var pages = _totalPageCount > 1
                ? LocalizedText.Format(Strings.Catalog_PagesFormat, Math.Min(_nextPageNumber - 1, _totalPageCount), _totalPageCount)
                : string.Empty;
            return string.IsNullOrWhiteSpace(SearchQuery)
                ? LocalizedText.Format(Strings.Catalog_LoadedFormat, loaded, pages)
                : LocalizedText.Format(Strings.Catalog_ShownFormat, shown, loaded, pages);
        }
    }

    public async Task LoadInitialAsync(ApProCatalogCategory category, bool forceRefresh = false)
    {
        if (_isDisposed)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _loadGeneration);
        var session = new LoadSession(generation, new CancellationTokenSource());
        var previous = Interlocked.Exchange(ref _currentSession, session);
        var cancellationToken = session.Token;
        if (previous is not null)
        {
            try
            {
                await previous.Cancellation.CancelAsync();
            }
            finally
            {
                previous.Cancellation.Dispose();
            }
        }

        if (_isDisposed || generation != _loadGeneration || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            SelectedCategory = category;
            _loadError = null;
            IsLoading = true;
            IsLoadingMore = false;
            _isSearchLoadingAll = false;
            StatusText = Strings.Catalog_LoadingService;
            OnPropertyChanged(nameof(CatalogProgressText));

            DisposeItems();
            _nextPageNumber = 1;
            _totalPageCount = 1;
            HasMorePages = false;

            var page = await _catalogService.LoadPageAsync(category, _nextPageNumber, forceRefresh, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_isDisposed || generation != _loadGeneration)
            {
                return;
            }

            AddItems(page.Items, cancellationToken);
            _totalPageCount = page.TotalPages;
            _nextPageNumber = page.PageNumber + 1;
            HasMorePages = page.Items.Count > 0 && _nextPageNumber <= _totalPageCount;

            UpdateEmptyStatus();
            OnPropertyChanged(nameof(CatalogProgressText));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isDisposed || generation != _loadGeneration)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (!_isDisposed && generation == _loadGeneration)
            {
                _loadError = Strings.Catalog_Unavailable;
            }
        }
        finally
        {
            if (!_isDisposed && !cancellationToken.IsCancellationRequested && generation == _loadGeneration)
            {
                IsLoading = false;
                UpdateEmptyStatus();
                _ = EnsureAllPagesLoadedForSearchAsync();
            }
        }
    }

    public async Task LoadNextPageAsync()
    {
        var session = _currentSession;
        if (_isDisposed || IsLoading || IsLoadingMore || !HasMorePages || session is null)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref session.PageLoadActive, 1, 0) != 0)
        {
            await Task.Delay(50);
            return;
        }

        var generation = session.Generation;
        var cancellationToken = session.Token;
        try
        {
            if (_isDisposed || generation != _loadGeneration || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            IsLoadingMore = true;
            _loadError = null;
            UpdateEmptyStatus();
            var page = await _catalogService.LoadPageAsync(SelectedCategory, _nextPageNumber, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_isDisposed || generation != _loadGeneration)
            {
                return;
            }

            AddItems(page.Items, cancellationToken);
            _totalPageCount = Math.Max(_totalPageCount, page.TotalPages);
            _nextPageNumber = page.PageNumber + 1;
            HasMorePages = page.Items.Count > 0 && _nextPageNumber <= _totalPageCount;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _isDisposed || generation != _loadGeneration)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (!_isDisposed && generation == _loadGeneration)
            {
                _loadError = Strings.Catalog_PageFailed;
                HasMorePages = false;
            }
        }
        finally
        {
            if (!_isDisposed && generation == _loadGeneration)
            {
                IsLoadingMore = false;
                UpdateEmptyStatus();
                OnPropertyChanged(nameof(CatalogProgressText));
            }

            Volatile.Write(ref session.PageLoadActive, 0);
        }
    }

    public static void OpenListing(ModCatalogItemViewModel? item)
    {
        if (item is not null)
        {
            DialogService.OpenUrl(item.DetailUrl);
        }
    }

    public static void OpenWebsite() => DialogService.OpenUrl("https://ap-pro.ru/");

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        Interlocked.Increment(ref _loadGeneration);
        var session = Interlocked.Exchange(ref _currentSession, null);
        session?.Cancellation.Cancel();
        session?.Cancellation.Dispose();
        DisposeItems();
    }

    private const int MaxCachedThumbnails = 60;
    private readonly LinkedList<ModCatalogItemViewModel> _thumbnailLru = new();
    private readonly Dictionary<ModCatalogItemViewModel, LinkedListNode<ModCatalogItemViewModel>> _thumbnailNodes = [];

    private void AddItems(IEnumerable<ApProModListing> listings, CancellationToken cancellationToken)
    {
        var existingUrls = _allItems.Select(item => item.DetailUrl).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var listing in listings.Where(listing => existingUrls.Add(listing.DetailUrl)))
        {
            var item = new ModCatalogItemViewModel(listing, _catalogService, cancellationToken, TouchThumbnailLru);
            _allItems.Add(item);
            if (MatchesSearch(item))
            {
                Items.Add(item);
            }
        }

        UpdateEmptyStatus();
        OnPropertyChanged(nameof(CatalogProgressText));
    }

    private void TouchThumbnailLru(ModCatalogItemViewModel item)
    {
        if (_isDisposed)
        {
            return;
        }

        if (_thumbnailNodes.TryGetValue(item, out var existing))
        {
            _thumbnailLru.Remove(existing);
            _thumbnailLru.AddLast(existing);
            return;
        }

        var node = _thumbnailLru.AddLast(item);
        _thumbnailNodes[item] = node;
        while (_thumbnailLru.Count > MaxCachedThumbnails && _thumbnailLru.First is { } oldest)
        {
            _thumbnailLru.RemoveFirst();
            _thumbnailNodes.Remove(oldest.Value);
            if (!oldest.Value.IsVisibleInViewport)
            {
                oldest.Value.ClearThumbnail();
            }
        }
    }

    private void DisposeItems()
    {
        _thumbnailLru.Clear();
        _thumbnailNodes.Clear();
        foreach (var item in _allItems)
        {
            item.Dispose();
        }

        _allItems.Clear();
        Items.Clear();
        OnPropertyChanged(nameof(CatalogProgressText));
    }

    private void ApplyFilter()
    {
        Items.Clear();
        foreach (var item in _allItems.Where(MatchesSearch))
        {
            Items.Add(item);
        }

        UpdateEmptyStatus();
        OnPropertyChanged(nameof(CatalogProgressText));
    }

    private bool MatchesSearch(ModCatalogItemViewModel item)
    {
        var query = SearchQuery.Trim();
        return string.IsNullOrWhiteSpace(query) ||
               item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private void UpdateEmptyStatus()
    {
        if (_loadError is not null)
        {
            StatusText = _loadError;
            return;
        }

        if (Items.Count > 0 || IsLoading)
        {
            StatusText = string.Empty;
            return;
        }

        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            StatusText = Strings.Catalog_Empty;
            return;
        }

        StatusText = _isSearchLoadingAll || IsLoadingMore || HasMorePages
            ? Strings.Catalog_Searching
            : Strings.Catalog_NoResults;
    }

    private async Task EnsureAllPagesLoadedForSearchAsync()
    {
        var session = _currentSession;
        if (_isDisposed ||
            string.IsNullOrWhiteSpace(SearchQuery) ||
            _isSearchLoadingAll ||
            IsLoading ||
            !HasMorePages ||
            session is null)
        {
            return;
        }

        var generation = session.Generation;
        var cancellationToken = session.Token;
        try
        {
            _isSearchLoadingAll = true;
            UpdateEmptyStatus();
            while (!_isDisposed &&
                   !cancellationToken.IsCancellationRequested &&
                   !string.IsNullOrWhiteSpace(SearchQuery) &&
                   generation == _loadGeneration &&
                   HasMorePages)
            {
                if (IsLoadingMore)
                {
                    await Task.Delay(50, cancellationToken);
                    continue;
                }

                await LoadNextPageAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            if (!_isDisposed && generation == _loadGeneration)
            {
                _loadError = Strings.Catalog_PageFailed;
            }
        }
        finally
        {
            if (!_isDisposed && generation == _loadGeneration)
            {
                _isSearchLoadingAll = false;
                UpdateEmptyStatus();
            }
        }
    }

    private sealed class LoadSession(int generation, CancellationTokenSource cancellation)
    {
        public int Generation { get; } = generation;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public CancellationToken Token { get; } = cancellation.Token;
        public int PageLoadActive;
    }
}

public sealed class ModCatalogItemViewModel : ObservableObject, IDisposable
{
    private readonly ApProModListing _listing;
    private readonly ApProCatalogService _catalogService;
    private readonly CancellationToken _parentCancellation;
    private readonly Action<ModCatalogItemViewModel>? _onThumbnailReady;
    private readonly object _thumbnailSync = new();
    private CancellationTokenSource? _thumbnailCancellation;
    private BitmapImage? _thumbnail;
    private bool _isVisibleInViewport;
    private bool _isLoadingThumbnail;
    private bool _isDisposed;

    public ModCatalogItemViewModel(
        ApProModListing listing,
        ApProCatalogService catalogService,
        CancellationToken parentCancellation,
        Action<ModCatalogItemViewModel>? onThumbnailReady = null)
    {
        _listing = listing;
        _catalogService = catalogService;
        _parentCancellation = parentCancellation;
        _onThumbnailReady = onThumbnailReady;
    }

    public string Title => _listing.Title;
    public string Description => _listing.Description;
    public string DetailUrl => _listing.DetailUrl;
    internal bool IsVisibleInViewport => _isVisibleInViewport;
    public string Metadata => string.Join("  ", new[]
    {
        _listing.Rating is null ? null : LocalizedText.Format(Strings.Catalog_RatingFormat, _listing.Rating),
        _listing.Views
    }.Where(value => !string.IsNullOrWhiteSpace(value))!);

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        private set => SetProperty(ref _thumbnail, value);
    }

    public void StartThumbnailLoading() => SetVisible(true);

    public void SetVisible(bool visible)
    {
        if (string.IsNullOrWhiteSpace(_listing.ThumbnailUrl))
        {
            _isVisibleInViewport = visible;
            return;
        }

        CancellationTokenSource? toCancel = null;
        var shouldStartLoad = false;
        lock (_thumbnailSync)
        {
            if (_isDisposed)
            {
                return;
            }

            _isVisibleInViewport = visible;
            if (visible)
            {
                if (_thumbnail is not null || _isLoadingThumbnail)
                {
                    if (_thumbnail is not null)
                    {
                        _onThumbnailReady?.Invoke(this);
                    }
                    return;
                }

                _thumbnailCancellation?.Dispose();
                _thumbnailCancellation = new CancellationTokenSource();
                _isLoadingThumbnail = true;
                shouldStartLoad = true;
            }
            else if (_isLoadingThumbnail)
            {
                toCancel = _thumbnailCancellation;
                _thumbnailCancellation = null;
                _isLoadingThumbnail = false;
            }
        }

        if (toCancel is not null)
        {
            toCancel.Cancel();
            toCancel.Dispose();
        }

        if (shouldStartLoad)
        {
            _ = LoadThumbnailAsync();
        }
    }

    internal void ClearThumbnail()
    {
        if (!_isVisibleInViewport && !_isDisposed)
        {
            Thumbnail = null;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cancellation;
        lock (_thumbnailSync)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            _isVisibleInViewport = false;
            _isLoadingThumbnail = false;
            cancellation = _thumbnailCancellation;
            _thumbnailCancellation = null;
        }

        cancellation?.Cancel();
        cancellation?.Dispose();
        Thumbnail = null;
    }

    private async Task LoadThumbnailAsync()
    {
        CancellationTokenSource? linked = null;
        CancellationTokenSource? ownedSource;
        try
        {
            lock (_thumbnailSync)
            {
                if (_isDisposed || !_isVisibleInViewport || _thumbnailCancellation is null)
                {
                    _isLoadingThumbnail = false;
                    return;
                }

                ownedSource = _thumbnailCancellation;
                linked = CancellationTokenSource.CreateLinkedTokenSource(_parentCancellation, ownedSource.Token);
            }

            var bytes = await _catalogService.DownloadThumbnailAsync(_listing.ThumbnailUrl!, linked.Token);
            if (bytes is null || _isDisposed || !_isVisibleInViewport || linked.IsCancellationRequested)
            {
                return;
            }

            var image = await Task.Run(() => DecodeThumbnail(bytes), linked.Token);
            if (!_isDisposed && _isVisibleInViewport && !linked.IsCancellationRequested)
            {
                Thumbnail = image;
                _onThumbnailReady?.Invoke(this);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch
        {
            // The listing stays usable when its preview is unavailable.
        }
        finally
        {
            lock (_thumbnailSync)
            {
                _isLoadingThumbnail = false;
            }

            linked?.Dispose();
        }
    }

    private static BitmapImage DecodeThumbnail(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 460;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
