using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using Angor.Sdk.Common;
using Angor.Sdk.Funding.Investor;
using Angor.Sdk.Funding.Investor.Operations;
using Angor.Sdk.Funding.Projects;
using Angor.Sdk.Funding.Projects;
using Angor.Sdk.Funding.Projects.Dtos;
using Angor.Sdk.Funding.Projects.Operations;
using Angor.Sdk.Funding.Shared;
using Angor.Shared;
using Angor.Shared.Models;
using Avalonia.Media.Imaging;
using App.UI.Sections.Portfolio;
using App.UI.Shared;
using App.UI.Shared.Helpers;
using App.UI.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace App.UI.Sections.FindProjects;

public class ProjectFaqItemViewModel
{
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
}

public class ProjectMediaItemViewModel
{
    public string Url { get; set; } = "";
    public string Type { get; set; } = "image";
    public bool IsVideo => Type.Equals("video", StringComparison.OrdinalIgnoreCase);
    public string DisplayType => IsVideo ? "Video" : "Image";
}

/// <summary>
/// Project data model for the UI. When SDK data is available, mapped from ProjectDto.
/// </summary>
public class ProjectItemViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public string ProjectName { get; set; } = "";
    public string ShortDescription { get; set; } = "";
    public string Description { get; set; } = "";

    private string _profileDescription = "";
    public string ProfileDescription
    {
        get => _profileDescription;
        set
        {
            _profileDescription = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayDescription));
            OnPropertyChanged(nameof(HasDisplayDescription));
        }
    }

    public string DisplayDescription => !string.IsNullOrWhiteSpace(ProfileDescription)
        ? ProfileDescription
        : Description;

    public bool HasDisplayDescription => !string.IsNullOrWhiteSpace(DisplayDescription);

    private bool _isProfileLoading;
    public bool IsProfileLoading
    {
        get => _isProfileLoading;
        set
        {
            _isProfileLoading = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowProfileAccordions));
        }
    }

    private bool _profileLoaded;
    public bool ProfileLoaded
    {
        get => _profileLoaded;
        set
        {
            _profileLoaded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowProfileAccordions));
            OnPropertyChanged(nameof(ShowFaqEmptyState));
            OnPropertyChanged(nameof(ShowMembersEmptyState));
            OnPropertyChanged(nameof(ShowMediaEmptyState));
        }
    }

    public ObservableCollection<ProjectFaqItemViewModel> FaqItems { get; } = new();
    public ObservableCollection<string> MemberPubkeys { get; } = new();
    public ObservableCollection<ProjectMediaItemViewModel> MediaItems { get; } = new();

    public bool HasFaqItems => FaqItems.Count > 0;
    public bool HasMemberPubkeys => MemberPubkeys.Count > 0;
    public bool HasMediaItems => MediaItems.Count > 0;
    public bool ShowProfileAccordions => IsProfileLoading || ProfileLoaded;
    public bool ShowFaqEmptyState => ProfileLoaded && !HasFaqItems;
    public bool ShowMembersEmptyState => ProfileLoaded && !HasMemberPubkeys;
    public bool ShowMediaEmptyState => ProfileLoaded && !HasMediaItems;

    private int _investorCount;
    public int InvestorCount
    {
        get => _investorCount;
        set { _investorCount = value; OnPropertyChanged(); }
    }

    public string InvestorLabel { get; set; } = "Investors";

    private string _raised = "0.00000";
    public string Raised
    {
        get => _raised;
        set { _raised = value; OnPropertyChanged(); }
    }

    public string Target { get; set; } = "0.00000";
    public string TargetLabel { get; set; } = "Target:";

    private double _progress;
    public double Progress
    {
        get => _progress;
        set { _progress = value; OnPropertyChanged(); }
    }

    public string ProjectType { get; set; } = "Invest";
    public string Status { get; set; } = "Open";

    private string? _bannerUrl;
    public string? BannerUrl
    {
        get => _bannerUrl;
        set
        {
            _bannerUrl = value;
            ImageCacheService.LoadBitmapAsync(value, bmp => { BannerBitmap = bmp; OnPropertyChanged(nameof(BannerBitmap)); }, decodeWidth: 1280);
        }
    }

    private string? _avatarUrl;
    public string? AvatarUrl
    {
        get => _avatarUrl;
        set
        {
            _avatarUrl = value;
            ImageCacheService.LoadBitmapAsync(value, bmp => { AvatarBitmap = bmp; OnPropertyChanged(nameof(AvatarBitmap)); }, decodeWidth: 256);
        }
    }

    public Bitmap? BannerBitmap { get; private set; }
    public Bitmap? AvatarBitmap { get; private set; }
    public string ProjectId { get; set; } = "";
    public string FounderKey { get; set; } = "";
    public string NostrNpub { get; set; } = "";
    public string StartDate { get; set; } = "";
    public string EndDate { get; set; } = "";
    public string ExpiryDate { get; set; } = "";
    public string PenaltyDays { get; set; } = "30";
    public string PayoutFrequency { get; set; } = "Monthly";
    public long SubscriptionPrice { get; set; } = 20000;

    /// <summary>
    /// Penalty threshold in satoshis from the project's on-chain data.
    /// For Fund-type projects, investments below this amount are auto-approved.
    /// For Invest-type projects, all investments require founder approval regardless.
    /// Null means no threshold was set (treat as 0 -- auto-approve all for Fund type).
    /// </summary>
    public long? PenaltyThresholdSats { get; set; }

    /// <summary>Formatted subscription price display, e.g. "0.0002 BTC"</summary>
    public string SubscriptionPriceDisplay => $"{SubscriptionPrice.ToUnitBtc():G} {CurrencySymbol}";

    public ObservableCollection<InvestmentStageViewModel> Stages { get; set; } = new();

    /// <summary>
    /// Dynamic stage patterns from the project (Fund/Subscribe types).
    /// Investors select which pattern to use when funding.
    /// </summary>
    public List<DynamicStagePattern> DynamicStagePatterns { get; set; } = new();

    private Shared.ProjectType TypeEnum => ProjectTypeExtensions.FromDisplayString(ProjectType);
    public string OpportunityTitle => ProjectTypeTerminology.OpportunityTitle(TypeEnum);
    public string ActionButtonText => ProjectTypeTerminology.ActionButtonText(TypeEnum);
    public string InfoSectionTitle => ProjectTypeTerminology.InfoSectionTitle(TypeEnum);
    public string InvestorNoun => ProjectTypeTerminology.InvestorNounTotal(TypeEnum);
    public string TargetNoun => ProjectTypeTerminology.TargetNoun(TypeEnum);
    public string RaisedNoun => ProjectTypeTerminology.RaisedNoun(TypeEnum);

    public bool IsInvestmentType => ProjectType == "Invest";

    private bool _hasAlreadyInvested;
    public bool HasAlreadyInvested
    {
        get => _hasAlreadyInvested;
        set { _hasAlreadyInvested = value; OnPropertyChanged(); }
    }

    private string? _existingInvestmentAmount;
    public string? ExistingInvestmentAmount
    {
        get => _existingInvestmentAmount;
        set { _existingInvestmentAmount = value; OnPropertyChanged(); }
    }
    public bool IsFundType => ProjectType == "Fund";
    public bool IsSubscriptionType => ProjectType == "Subscription";
    public bool IsOpen => Status == "Open";
    public bool IsFunded => Status == "Funded";
    public bool IsFundingClosed => Status == "Funding Closed";

    private bool _hasInvested;
    public bool HasInvested
    {
        get => _hasInvested;
        set
        {
            if (_hasInvested == value) return;
            _hasInvested = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOpenAndNotInvested));
        }
    }

    /// <summary>True when the project is open AND the current user has NOT already invested.</summary>
    public bool IsOpenAndNotInvested => IsOpen && !HasInvested;

    public void ApplyProfileData(FetchProjectProfileData.FetchProjectProfileDataResponse data)
    {
        ProfileDescription = !string.IsNullOrWhiteSpace(data.ProjectContent)
            ? data.ProjectContent!
            : data.Metadata?.About ?? "";

        // Freshness: the profile fetch returns live kind-0 metadata from relays.
        // Apply banner/avatar changes so an updated profile (e.g. new logo) shows
        // immediately — the URL setters trigger a re-download through the image cache.
        if (!string.IsNullOrWhiteSpace(data.Metadata?.Banner) && data.Metadata.Banner != BannerUrl)
        {
            BannerUrl = data.Metadata.Banner;
            OnPropertyChanged(nameof(BannerUrl));
        }

        if (!string.IsNullOrWhiteSpace(data.Metadata?.Picture) && data.Metadata.Picture != AvatarUrl)
        {
            AvatarUrl = data.Metadata.Picture;
            OnPropertyChanged(nameof(AvatarUrl));
        }

        FaqItems.Clear();
        if (data.FaqItems != null)
        {
            foreach (FaqItem item in data.FaqItems)
            {
                if (string.IsNullOrWhiteSpace(item.Question) && string.IsNullOrWhiteSpace(item.Answer))
                    continue;

                FaqItems.Add(new ProjectFaqItemViewModel
                {
                    Question = item.Question ?? "",
                    Answer = item.Answer ?? ""
                });
            }
        }

        MemberPubkeys.Clear();
        if (data.MemberPubkeys != null)
        {
            foreach (string member in data.MemberPubkeys.Where(m => !string.IsNullOrWhiteSpace(m)))
                MemberPubkeys.Add(member);
        }

        MediaItems.Clear();
        if (data.MediaItems != null)
        {
            foreach (MediaItem item in data.MediaItems)
            {
                if (string.IsNullOrWhiteSpace(item.Url))
                    continue;

                MediaItems.Add(new ProjectMediaItemViewModel
                {
                    Url = item.Url ?? "",
                    Type = string.IsNullOrWhiteSpace(item.Type) ? "image" : item.Type!
                });
            }
        }

        ProfileLoaded = true;
        OnPropertyChanged(nameof(HasFaqItems));
        OnPropertyChanged(nameof(HasMemberPubkeys));
        OnPropertyChanged(nameof(HasMediaItems));
        OnPropertyChanged(nameof(ShowFaqEmptyState));
        OnPropertyChanged(nameof(ShowMembersEmptyState));
        OnPropertyChanged(nameof(ShowMediaEmptyState));
    }

    /// <summary>Currency symbol for display (e.g. "BTC", "TBTC")</summary>
    public string CurrencySymbol { get; set; } = "BTC";

    /// <summary>
    /// Map an SDK ProjectDto to a UI ProjectItemViewModel.
    /// </summary>
    public static ProjectItemViewModel FromDto(ProjectDto dto)
    {
        var targetBtc = (double)dto.TargetAmount.ToUnitBtc();
        var projectType = dto.ProjectType switch
        {
            Angor.Shared.Models.ProjectType.Fund => "Fund",
            Angor.Shared.Models.ProjectType.Subscribe => "Subscription",
            _ => "Invest"
        };
        var investorLabel = dto.ProjectType switch
        {
            Angor.Shared.Models.ProjectType.Fund => "Funders",
            Angor.Shared.Models.ProjectType.Subscribe => "Subscribers",
            _ => "Investors"
        };
        var targetLabel = dto.ProjectType switch
        {
            Angor.Shared.Models.ProjectType.Fund => "Goal:",
            Angor.Shared.Models.ProjectType.Subscribe => "Total Subscribers:",
            _ => "Target:"
        };

        var stages = new ObservableCollection<InvestmentStageViewModel>();
        if (dto.Stages != null)
        {
            foreach (var stage in dto.Stages)
            {
                stages.Add(new InvestmentStageViewModel
                {
                    StageNumber = stage.Index + 1,
                    Percentage = $"{stage.RatioOfTotal * 100:F0}%",
                    ReleaseDate = stage.ReleaseDate.ToString("dd MMM yyyy"),
                    Amount = stage.Amount.ToUnitBtc().ToString("F8", CultureInfo.InvariantCulture),
                    Status = "Pending"
                });
            }
        }

        var vm = new ProjectItemViewModel
        {
            ProjectName = dto.Name ?? "Untitled Project",
            ShortDescription = dto.ShortDescription ?? "",
            Description = dto.ShortDescription ?? "",
            Target = targetBtc.ToString("F5", CultureInfo.InvariantCulture),
            TargetLabel = targetLabel,
            ProjectType = projectType,
            InvestorLabel = investorLabel,
            Status = "Open",
            ProjectId = dto.Id?.Value ?? "",
            FounderKey = dto.FounderPubKey ?? "",
            NostrNpub = dto.NostrNpubKeyHex ?? "",
            StartDate = dto.FundingStartDate.ToString("dd MMM yyyy"),
            // Fund-type projects are open-ended: FundingEndDate is never set (stays
            // DateTime.MinValue) and would render as "01 Jan 0001".
            EndDate = dto.FundingEndDate > DateTime.MinValue
                ? dto.FundingEndDate.ToString("dd MMM yyyy")
                : "Open Ended",
            PenaltyDays = dto.PenaltyDuration.Days.ToString(),
            PenaltyThresholdSats = dto.PenaltyThreshold,
            Stages = stages,
            DynamicStagePatterns = dto.DynamicStagePatterns ?? new List<DynamicStagePattern>(),
            BannerUrl = dto.Banner?.ToString(),
            AvatarUrl = dto.Avatar?.ToString()
        };

        return vm;
    }
}

/// <summary>
/// FindProjects ViewModel -- connected to SDK for project discovery.
/// Falls back to sample data if SDK call fails.
/// </summary>
public partial class FindProjectsViewModel : ReactiveObject, IDisposable, INetworkSwitchAware
{
    /// <summary>
    /// Process-wide cache of the last successful Latest() DTOs.
    /// Populated by CompositionRoot's startup pre-warm and by each successful load.
    /// Lets new VM instances seed their Projects list synchronously so the tab
    /// feels instant even when the ~10s Nostr fetch hasn't completed yet.
    /// </summary>
    internal static IReadOnlyList<ProjectDto>? CachedDtos { get; set; }

    /// <summary>
    /// Monotonically increasing token bumped on every network switch.
    /// In-flight loads capture it at start and discard their results if it
    /// changed by the time they complete, preventing a stale pre-switch
    /// Latest() call from repopulating the list/caches with old-network data
    /// (mobile keeps the same VM instance alive across a network switch).
    /// </summary>
    private static int loadGeneration;

    /// <summary>Bump the load generation, invalidating all in-flight loads.</summary>
    internal static void InvalidateInFlightLoads() => Interlocked.Increment(ref loadGeneration);

    /// <summary>
    /// Disk cache key, qualified by network name so a cache written on one
    /// network is never seeded on another.
    /// </summary>
    internal static string CacheStoreKeyFor(string networkName) =>
        $"findprojects_cache_{networkName.ToLowerInvariant()}.json";

    /// <summary>
    /// Load persisted DTO cache from disk into <see cref="CachedDtos"/>.
    /// Called from CompositionRoot on startup so the first tap seeds from disk.
    /// </summary>
    internal static async Task LoadCachedDtosFromDiskAsync(IStore store, string networkName, ILogger logger)
    {
        var cacheStoreKey = CacheStoreKeyFor(networkName);
        logger.LogInformation("[FindProjects] disk-load: attempt key={Key}", cacheStoreKey);
        try
        {
            var result = await store.Load<List<ProjectDto>>(cacheStoreKey);
            if (!result.IsSuccess)
            {
                logger.LogInformation("[FindProjects] disk-load: Load() returned failure: {Error}", result.Error);
                return;
            }
            if (result.Value is null)
            {
                logger.LogInformation("[FindProjects] disk-load: result.Value was null");
                return;
            }
            if (result.Value.Count == 0)
            {
                logger.LogInformation("[FindProjects] disk-load: cache file was empty (0 items)");
                return;
            }
            CachedDtos = result.Value;
            logger.LogInformation("[FindProjects] disk-load: SUCCESS loaded {Count} cached projects", result.Value.Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[FindProjects] disk-load: threw {ExType}: {ExMsg}", ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>
    /// Persist the current <see cref="CachedDtos"/> to disk for the next app launch.
    /// Fire-and-forget; failures are logged and swallowed.
    /// </summary>
    internal static async Task SaveCachedDtosToDiskAsync(IStore store, string networkName, IReadOnlyList<ProjectDto> dtos, ILogger logger)
    {
        var cacheStoreKey = CacheStoreKeyFor(networkName);
        logger.LogInformation("[FindProjects] disk-save: attempt count={Count} key={Key}", dtos.Count, cacheStoreKey);
        try
        {
            var result = await store.Save(cacheStoreKey, dtos.ToList());
            if (result.IsSuccess)
                logger.LogInformation("[FindProjects] disk-save: SUCCESS wrote {Count} projects", dtos.Count);
            else
                logger.LogWarning("[FindProjects] disk-save: Save() returned failure: {Error}", result.Error);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[FindProjects] disk-save: threw {ExType}: {ExMsg}", ex.GetType().Name, ex.Message);
        }
    }

    private readonly IProjectAppService _projectAppService;
    private readonly Func<ProjectItemViewModel, InvestPageViewModel> _investPageFactory;
    private readonly PortfolioViewModel _portfolioViewModel;
    private readonly ICurrencyService _currencyService;
    private readonly IInvestmentAppService _investmentAppService;
    private readonly IWalletContext _walletContext;
    private readonly ILogger<FindProjectsViewModel> _logger;
    private readonly CompositeDisposable _disposables = new();


    /// <summary>Currency symbol from ICurrencyService (e.g. "BTC", "TBTC").</summary>
    public string CurrencySymbol => _currencyService.Symbol;

    [Reactive] private ProjectItemViewModel? selectedProject;
    [Reactive] private InvestPageViewModel? investPageViewModel;
    private int loadRequest;
    [Reactive] private bool hasLoadError;
    [Reactive] private string loadErrorTitle = "";
    [Reactive] private string loadErrorMessage = "";
    [Reactive] private bool isEmpty;
    [Reactive] private bool isLoading;
    [Reactive] private bool isInitialLoad = true;
    [Reactive] private string? searchText;
    [Reactive] private bool isSearching;
    [Reactive] private string? searchError;

    /// <summary>
    /// Search for a project by its on-chain project ID.
    /// Looks up the project on the blockchain, gets the nostr event ID from the
    /// OP_RETURN, fetches the nostr event, and opens the project detail.
    /// </summary>
    public async Task SearchByProjectIdAsync()
    {
        var projectId = SearchText?.Trim();
        if (string.IsNullOrEmpty(projectId))
            return;

        SearchError = null;
        IsSearching = true;
        _logger.LogInformation("Searching for project by ID: {ProjectId}", projectId);

        try
        {
            var result = await _projectAppService.TryGet(
                new TryGetProject.TryGetProjectRequest(new ProjectId(projectId)));

            if (result.IsFailure)
            {
                SearchError = $"Search failed: {result.Error}";
                _logger.LogWarning("Search failed for {ProjectId}: {Error}", projectId, result.Error);
                return;
            }

            var maybeProject = result.Value.Project;
            if (maybeProject.HasNoValue)
            {
                SearchError = "Project not found on the blockchain.";
                _logger.LogInformation("Project not found: {ProjectId}", projectId);
                return;
            }

            var dto = maybeProject.Value;
            var vm = ProjectItemViewModel.FromDto(dto);
            vm.CurrencySymbol = _currencyService.Symbol;

            // Load statistics for the found project
            try
            {
                var statsResult = await _projectAppService.GetProjectStatistics(new ProjectId(projectId));
                if (statsResult.IsSuccess)
                {
                    var stats = statsResult.Value;
                    var raisedBtc = (double)stats.TotalInvested.ToUnitBtc();
                    vm.Raised = raisedBtc.ToString("F5", System.Globalization.CultureInfo.InvariantCulture);
                    vm.InvestorCount = stats.TotalInvestors ?? 0;
                    if (double.TryParse(vm.Target, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var target) && target > 0)
                        vm.Progress = Math.Min(raisedBtc / target * 100, 100);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load stats for searched project {ProjectId}", projectId);
            }

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                SearchText = "";
                OpenProjectDetail(vm);
            });
        }
        catch (Exception ex)
        {
            SearchError = "An error occurred while searching.";
            _logger.LogError(ex, "Exception searching for project {ProjectId}", projectId);
        }
        finally
        {
            IsSearching = false;
        }
    }

    public void OpenProjectDetail(ProjectItemViewModel project)
    {
        _logger.LogInformation("Opening project detail: '{ProjectName}' (ID: {ProjectId})", project.ProjectName, project.ProjectId);
        SelectedProject = project;
        _ = LoadProfileDataAsync(project);
        _ = CheckExistingInvestmentAsync(project);

        // Kick a background refresh of cached profile metadata (TTL-gated) so any
        // founder profile update propagates to this user, not just the founder.
        if (!string.IsNullOrEmpty(project.ProjectId))
            _ = _projectAppService.RevalidateProjectMetadata(new ProjectId(project.ProjectId));
    }

    public void CloseProjectDetail()
    {
        _logger.LogInformation("Closing project detail");
        SelectedProject = null;
    }

    public void OpenInvestPage()
    {
        if (SelectedProject == null) return;
        _logger.LogInformation("Opening invest page for project '{ProjectName}' (ID: {ProjectId})",
            SelectedProject.ProjectName, SelectedProject.ProjectId);
        InvestPageViewModel = _investPageFactory(SelectedProject);
    }

    public void CloseInvestPage()
    {
        _logger.LogInformation("Closing invest page");
        InvestPageViewModel = null;
    }

    public ObservableCollection<ProjectItemViewModel> Projects { get; } = new();

    /// <summary>
    /// <see cref="Projects"/> re-chunked into rows of <see cref="CardColumnCount"/> cards so the
    /// view can render them through a VirtualizingStackPanel (one item = one row): only visible
    /// rows are materialized and recycled, instead of inflating every card in a plain
    /// ResponsiveGrid panel. Rebuilt whenever Projects or the column count changes.
    /// </summary>
    public ObservableCollection<ProjectRowViewModel> ProjectRows { get; } = new();

    /// <summary>
    /// How many card columns fit the current view width. Set by the view's code-behind
    /// (it owns the actual pixel width); changing it re-chunks <see cref="ProjectRows"/>.
    /// </summary>
    [Reactive] private int cardColumnCount = 1;

    private void RebuildProjectRows()
    {
        var cols = Math.Max(1, CardColumnCount);
        ProjectRows.Clear();
        for (var i = 0; i < Projects.Count; i += cols)
        {
            var count = Math.Min(cols, Projects.Count - i);
            var cards = new List<ProjectItemViewModel>(count);
            for (var j = 0; j < count; j++)
                cards.Add(Projects[i + j]);
            ProjectRows.Add(new ProjectRowViewModel(cards, cols));
        }
    }

    private async Task LoadProfileDataAsync(ProjectItemViewModel project)
    {
        if (string.IsNullOrWhiteSpace(project.ProjectId) || project.ProfileLoaded || project.IsProfileLoading)
            return;

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => project.IsProfileLoading = true);

        try
        {
            Result<FetchProjectProfileData.FetchProjectProfileDataResponse> result =
                await _projectAppService.FetchProjectProfileData(new ProjectId(project.ProjectId));

            if (result.IsFailure)
            {
                _logger.LogDebug("Failed to load profile data for project {ProjectId}: {Error}",
                    project.ProjectId, result.Error);
                return;
            }

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                project.ApplyProfileData(result.Value);
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error loading profile data for project {ProjectId}", project.ProjectId);
        }
        finally
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => project.IsProfileLoading = false);
        }
    }

    /// <summary>
    /// Check if any wallet has already invested in this project via the on-chain indexer.
    /// If found but missing from the local portfolio, the SDK auto-recovers it.
    /// </summary>
    private async Task CheckExistingInvestmentAsync(ProjectItemViewModel project)
    {
        if (string.IsNullOrEmpty(project.ProjectId) || string.IsNullOrEmpty(project.FounderKey))
            return;

        var wallets = _walletContext.Wallets.ToList();
        if (wallets.Count == 0) return;

        try
        {
            foreach (var wallet in wallets)
            {
                var result = await _investmentAppService.CheckExistingInvestment(
                    new CheckExistingInvestment.CheckExistingInvestmentRequest(
                        wallet.Id, new ProjectId(project.ProjectId), project.FounderKey));

                if (result.IsSuccess && result.Value.HasExistingInvestment)
                {
                    var amountBtc = result.Value.InvestedAmountSats.ToUnitBtc();
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        project.HasAlreadyInvested = true;
                        project.ExistingInvestmentAmount = $"{amountBtc:G} {_currencyService.Symbol}";
                    });

                    if (result.Value.WasRecovered)
                    {
                        _logger.LogInformation(
                            "Recovered missing investment in '{ProjectName}' ({Amount} sats) from on-chain data",
                            project.ProjectName, result.Value.InvestedAmountSats);
                    }

                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error checking existing investment for project {ProjectId}", project.ProjectId);
        }
    }

    public FindProjectsViewModel(
        IProjectAppService projectAppService,
        Func<ProjectItemViewModel, InvestPageViewModel> investPageFactory,
        PortfolioViewModel portfolioViewModel,
        ICurrencyService currencyService,
        IInvestmentAppService investmentAppService,
        IWalletContext walletContext,
        ILogger<FindProjectsViewModel> logger)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        _projectAppService = projectAppService;
        _investPageFactory = investPageFactory;
        _portfolioViewModel = portfolioViewModel;
        _currencyService = currencyService;
        _investmentAppService = investmentAppService;
        _walletContext = walletContext;
        _logger = logger;

        var fieldsMs = sw.ElapsedMilliseconds;
        _logger.LogInformation("FindProjectsViewModel created");

        sw.Restart();
        // When the portfolio investments change, re-check HasInvested flags
        Observable.FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => _portfolioViewModel.Investments.CollectionChanged += h,
                h => _portfolioViewModel.Investments.CollectionChanged -= h)
            .Throttle(TimeSpan.FromMilliseconds(250))
            .Subscribe(_ => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateHasInvestedFlags))
            .DisposeWith(_disposables);

        // Re-chunk virtualized rows when the flat project list changes. Chunking is
        // O(n) and trivially cheap, so we rebuild synchronously per mutation (this also
        // keeps headless tests deterministic — no throttle/dispatcher race)...
        Projects.CollectionChanged += (_, _) =>
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                RebuildProjectRows();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(RebuildProjectRows);
        };

        // ...and when the view reports a width-driven column-count change.
        this.WhenAnyValue(x => x.CardColumnCount)
            .DistinctUntilChanged()
            .Subscribe(_ => RebuildProjectRows())
            .DisposeWith(_disposables);
        var subscribeMs = sw.ElapsedMilliseconds;

        sw.Restart();
        // Seed Projects from the process-wide cache if the startup pre-warm (or a
        // previous VM instance) already fetched Latest(). User sees results instantly
        // on tab-switch; background refresh follows.
        //
        // On first load we only show the first page; the rest are held in
        // _pendingItems and revealed by LoadMore() as the user scrolls.
        var seedMs = sw.ElapsedMilliseconds;

        sw.Restart();

        // Defer cache seeding so the view renders immediately with skeleton
        // placeholders. Once the UI is up, we post back to seed from the
        // in-memory cache (near-instant) and then kick off the network refresh.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (CachedDtos is { Count: > 0 } seed)
            {
                var mapped = new List<ProjectItemViewModel>(seed.Count);
                foreach (var dto in seed)
                {
                    var vm = ProjectItemViewModel.FromDto(dto);
                    vm.CurrencySymbol = _currencyService.Symbol;
                    mapped.Add(vm);
                }
                SeedPaged(mapped);
                UpdateHasInvestedFlags();
                IsInitialLoad = false;
            }

            // Run load on threadpool so the synchronous prefix of
            // _projectAppService.Latest() doesn't block the UI thread.
            _ = Task.Run(LoadProjectsFromSdkAsync);
        }, Avalonia.Threading.DispatcherPriority.Background);
        var loadKickMs = sw.ElapsedMilliseconds;

        _logger.LogInformation(
            "[FindProjectsViewModel.ctor] fields={Fields}ms subscribe={Subscribe}ms seed={SeedMs}ms loadKick={LoadKick}ms (cache seed + load deferred to dispatcher)",
            fieldsMs, subscribeMs, seedMs, loadKickMs);
    }

    /// <summary>
    /// Load latest projects from the SDK (Nostr relays).
    /// Falls back to empty list on failure.
    /// </summary>
    public void ResetAfterNetworkSwitch()
    {
        // Invalidate any in-flight Latest() call from before the switch so it
        // cannot repopulate Projects/CachedDtos/disk cache with old-network data
        // (on mobile this VM instance stays alive across the switch).
        InvalidateInFlightLoads();
        CloseInvestPage();
        CloseProjectDetail();
        CachedDtos = null;
        Projects.Clear();
        pendingItems.Clear();
        HasMoreItems = false;
        IsInitialLoad = true;
        _ = Task.Run(LoadProjectsFromSdkAsync);
    }

    public async Task LoadProjectsFromSdkAsync()
    {
        // Capture the generation and network at start; if a network switch
        // happens while Latest() is in flight, the results are discarded.
        int request = Interlocked.Increment(ref loadRequest);
        var generation = Volatile.Read(ref loadGeneration);
        bool IsCurrent() => request == Volatile.Read(ref loadRequest)
            && generation == Volatile.Read(ref loadGeneration);
        var networkName = App.Services.GetRequiredService<INetworkConfiguration>().GetNetwork().Name;
        var pl = App.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ProjectsLoad");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        pl.LogInformation("[ProjectsLoad] t=0ms begin");

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!IsCurrent()) return;
            IsLoading = true;
            HasLoadError = false;
            IsEmpty = false;
            IsInitialLoad = Projects.Count == 0;
        });
        pl.LogInformation("[ProjectsLoad] t={T}ms IsLoading=true", sw.ElapsedMilliseconds);

        // Watchdog: warn every 3s if Latest() still hasn't returned.
        using var cts = new CancellationTokenSource();
        var watchdog = Task.Run(async () =>
        {
            int tick = 0;
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    await Task.Delay(3000, cts.Token);
                    tick++;
                    pl.LogWarning("[ProjectsLoad] t={T}ms still awaiting Latest() tick={Tick}",
                        sw.ElapsedMilliseconds, tick);
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            pl.LogInformation("[ProjectsLoad] t={T}ms calling Latest()", sw.ElapsedMilliseconds);
            var callSw = System.Diagnostics.Stopwatch.StartNew();
            var result = await _projectAppService.Latest(new LatestProjects.LatestProjectsRequest());
            callSw.Stop();
            cts.Cancel();

            pl.LogInformation("[ProjectsLoad] t={T}ms Latest() returned in {CallMs}ms success={Success}",
                sw.ElapsedMilliseconds, callSw.ElapsedMilliseconds, result.IsSuccess);

            if (result.IsSuccess)
            {
                // A network switch happened while Latest() was in flight: these
                // results belong to the old network — discard them entirely.
                if (!IsCurrent())
                {
                    pl.LogWarning("[ProjectsLoad] t={T}ms discarding stale results (network switched mid-load, gen {Old} != {New})",
                        sw.ElapsedMilliseconds, generation, Volatile.Read(ref loadGeneration));
                    return;
                }

                var dtos = result.Value.Projects;
                var dtoCount = dtos.Count();
                pl.LogInformation("[ProjectsLoad] t={T}ms got {Count} dtos", sw.ElapsedMilliseconds, dtoCount);

                // Update process-wide seed cache so the next VM instance (e.g. after
                // tab re-open with a fresh DI-scoped transient) shows data instantly.
                var cachedCopy = dtos.ToList();
                CachedDtos = cachedCopy;

                // Persist to disk (fire-and-forget) so next app launch shows projects
                // instantly while the SDK fetch runs in background.
                _ = SaveCachedDtosToDiskAsync(
                    App.Services.GetRequiredService<IStore>(),
                    networkName,
                    cachedCopy,
                    App.Services.GetRequiredService<ILoggerFactory>().CreateLogger("FindProjectsCache"));

                var mapSw = System.Diagnostics.Stopwatch.StartNew();
                var items = new List<ProjectItemViewModel>(dtoCount);
                foreach (var dto in dtos)
                {
                    var vm = ProjectItemViewModel.FromDto(dto);
                    vm.CurrencySymbol = _currencyService.Symbol;
                    items.Add(vm);
                }
                mapSw.Stop();
                pl.LogInformation("[ProjectsLoad] t={T}ms mapped {Count} items in {MapMs}ms",
                    sw.ElapsedMilliseconds, items.Count, mapSw.ElapsedMilliseconds);

                var uiSw = System.Diagnostics.Stopwatch.StartNew();
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!IsCurrent()) return;
                    // Re-seed paged: show first page immediately, hold rest in _pendingItems
                    SeedPaged(items);
                    IsEmpty = items.Count == 0;
                    UpdateHasInvestedFlags();
                });
                uiSw.Stop();
                pl.LogInformation("[ProjectsLoad] t={T}ms UI update {UiMs}ms Projects.Count={PC}",
                    sw.ElapsedMilliseconds, uiSw.ElapsedMilliseconds, Projects.Count);

                // Fire-and-forget statistics loading for each project
                _ = LoadProjectStatisticsAsync();
            }
            else
            {
                pl.LogWarning("[ProjectsLoad] t={T}ms Latest() failed: {Error}",
                    sw.ElapsedMilliseconds, result.Error);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (IsCurrent()) ShowLoadError(result.Error, networkName);
                });
            }
        }
        catch (Exception ex)
        {
            cts.Cancel();
            pl.LogError(ex, "[ProjectsLoad] t={T}ms exception: {ExType}: {ExMsg}",
                sw.ElapsedMilliseconds, ex.GetType().Name, ex.Message);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsCurrent()) ShowLoadError();
            });
            if (ex.InnerException != null)
                pl.LogError(ex.InnerException, "[ProjectsLoad] inner: {ExType}: {ExMsg}",
                    ex.InnerException.GetType().Name, ex.InnerException.Message);
        }
        finally
        {
            cts.Cancel();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrent()) return;
                IsLoading = false;
                IsInitialLoad = false;
            });

            pl.LogInformation("[ProjectsLoad] t={T}ms DONE", sw.ElapsedMilliseconds);
        }
    }

    private void ShowLoadError(string? error = null, string? networkName = null)
    {
        HasLoadError = true;
        IsEmpty = false;

        if (Projects.Count > 0)
        {
            LoadErrorTitle = "Couldn't refresh projects";
            LoadErrorMessage = "You can still browse your saved projects. We couldn't get the latest updates. Try again in a moment.";
            return;
        }

        switch (error)
        {
            case ProjectDiscoveryErrors.IndexerUnavailable:
                LoadErrorTitle = "Indexer unavailable";
                LoadErrorMessage = "We found projects on the Nostr relays but couldn't verify them with the indexer. Check your indexer in Connection settings and try again.";
                break;
            case ProjectDiscoveryErrors.NoValidProjects:
                LoadErrorTitle = "No verified projects found";
                LoadErrorMessage = networkName is null
                    ? "The projects published on the relays could not be verified on-chain. Try again in a moment."
                    : $"The projects published on the relays could not be verified on the {networkName} network. Make sure you're on the right network and try again.";
                break;
            default:
                LoadErrorTitle = "Let's get you connected";
                LoadErrorMessage = "We couldn't reach the project services after trying available connections. Check your connection and try again.";
                break;
        }
    }

    /// <summary>
    /// Fetch project statistics (investor count, raised amount) for all loaded projects.
    /// Updates each ProjectItemViewModel in-place as results arrive.
    /// </summary>
    private async Task LoadProjectStatisticsAsync()
    {
        var tasks = Projects
            .Where(p => !string.IsNullOrEmpty(p.ProjectId))
            .Select(async project =>
            {
                try
                {
                    var statsResult = await _projectAppService.GetProjectStatistics(
                        new ProjectId(project.ProjectId));

                    if (statsResult.IsSuccess)
                    {
                        var stats = statsResult.Value;
                        var raisedBtc = (double)stats.TotalInvested.ToUnitBtc();
                        project.Raised = raisedBtc.ToString("F5", CultureInfo.InvariantCulture);
                        project.InvestorCount = stats.TotalInvestors ?? 0;

                        // Compute progress as percentage of target
                        if (double.TryParse(project.Target, NumberStyles.Float, CultureInfo.InvariantCulture, out var target) && target > 0)
                        {
                            project.Progress = Math.Min(raisedBtc / target * 100, 100);
                        }
                    }
                    else
                    {
                        _logger.LogDebug("GetProjectStatistics failed for {ProjectId}: {Error}", project.ProjectId, statsResult.Error);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error loading statistics for project {ProjectId}", project.ProjectId);
                }
            });

        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Cross-reference loaded projects with the user's portfolio investments
    /// to set HasInvested flags on each ProjectItemViewModel.
    /// </summary>
    private void UpdateHasInvestedFlags()
    {
        var investedProjectIds = _portfolioViewModel.Investments
            .Select(i => i.ProjectIdentifier)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var project in Projects)
        {
            project.HasInvested = investedProjectIds.Contains(project.ProjectId);
        }

        _logger.LogDebug("Updated HasInvested flags: {InvestedCount} of {TotalCount} projects marked as invested",
            Projects.Count(p => p.HasInvested), Projects.Count);
    }

    /// <summary>
    /// Number of cards revealed per page. Mobile uses a small batch (4) paired
    /// with an explicit "Load More" button so users control reveal pacing and
    /// we never stutter-inflate a long list during a scroll flick. Desktop
    /// keeps the larger batch -- the viewport has room and no auto-scroll
    /// trigger runs there either.
    /// </summary>
    public static int PageSize =>
        (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()) ? 4 : 12;

    private readonly List<ProjectItemViewModel> pendingItems = new();

    /// <summary>
    /// True when there are more items waiting to be revealed via <see cref="LoadMore"/>.
    /// Bound by the view to show/hide the "Load More" button.
    /// </summary>
    [Reactive] private bool hasMoreItems;

    /// <summary>
    /// True while a <see cref="LoadMore"/> batch is being drained. Used by the
    /// view to disable the Load More button and show a spinner so repeated
    /// taps don't pile up concurrent layout invalidations.
    /// </summary>
    [Reactive] private bool isLoadingMore;

    /// <summary>
    /// Replace <see cref="Projects"/> with the first <see cref="PageSize"/> items from
    /// <paramref name="all"/>, and stash the remainder in <see cref="pendingItems"/>
    /// for <see cref="LoadMore"/> to reveal when the user taps the "Load More"
    /// button. Must be called on the UI thread.
    ///
    /// Both mobile (PageSize=4) and desktop (PageSize=12) inflate the initial
    /// page synchronously. The mobile batch is small enough that there's no
    /// stagger benefit, and synchronous inflate guarantees visible content on
    /// first frame without any dispatcher fragility.
    /// </summary>
    private void SeedPaged(List<ProjectItemViewModel> all)
    {
        Projects.Clear();
        pendingItems.Clear();

        var initial = Math.Min(PageSize, all.Count);
        for (var i = 0; i < initial; i++)
            Projects.Add(all[i]);

        for (var i = initial; i < all.Count; i++)
            pendingItems.Add(all[i]);

        HasMoreItems = pendingItems.Count > 0;
        _logger.LogInformation("[Paged] seed visible={Visible} pending={Pending} hasMore={HasMore}",
            Projects.Count, pendingItems.Count, HasMoreItems);
    }

    /// <summary>
    /// Reveal the next page of projects. Called by the view when the user taps
    /// the "Load More" button. Safe to call when there are no pending items
    /// (no-op). Toggles <see cref="IsLoadingMore"/> across the insert so the
    /// view can show a spinner and disable the button while the batch drains.
    /// </summary>
    public void LoadMore()
    {
        if (pendingItems.Count == 0) return;
        if (IsLoadingMore) return;
        IsLoadingMore = true;

        var take = Math.Min(PageSize, pendingItems.Count);
        var batch = pendingItems.GetRange(0, take);
        pendingItems.RemoveRange(0, take);
        HasMoreItems = pendingItems.Count > 0;

        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
        {
            // Post the whole batch in a single ApplicationIdle tick so the
            // ResponsiveGrid does one layout pass per batch, and the button's
            // spinner gets a frame to paint before we block on inflate.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                foreach (var item in batch)
                    Projects.Add(item);
                UpdateHasInvestedFlags();
                IsLoadingMore = false;
            }, Avalonia.Threading.DispatcherPriority.ApplicationIdle);
        }
        else
        {
            foreach (var item in batch)
                Projects.Add(item);
            UpdateHasInvestedFlags();
            IsLoadingMore = false;
        }

        _logger.LogInformation("[Paged] LoadMore revealed={Take} visible={Visible} pending={Pending}",
            take, Projects.Count, pendingItems.Count);
    }

    public void Dispose()
    {
        _disposables.Dispose();
    }
}
