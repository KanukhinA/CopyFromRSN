using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using SP_CopyFromRSN.App;
using SP_CopyFromRSN.Models;
using SP_CopyFromRSN.Revit;
using SP_CopyFromRSN.Services;
using WinForms = System.Windows.Forms;

namespace SP_CopyFromRSN.UI
{
    /// <summary>ViewModel окна копирования моделей с RSN.</summary>
    public partial class CopyFromRsnViewModel : ObservableObject
    {
        private readonly UIApplication _uiApplication;
        private readonly string _revitVersion;
        private Dispatcher? _uiDispatcher;
        private DispatcherTimer? _scheduleTimer;

        private string _profileName = "По умолчанию";
        private string _sourceServer = string.Empty;
        private bool _useSourceRevitServer = true;
        private string _targetServer = string.Empty;
        private bool _useTargetRevitServer = true;
        private string _localDownloadFolder = @"C:\Temp\";
        private string _revitServerToolPath = string.Empty;
        private bool _repathLinks;
        private bool _suppressOpenWarnings = true;
        private bool _scheduleEnabled;
        private string _newRunTime = "08:00";
        private string _statusText = string.Empty;
        private bool _isBusy;
        private DateTime? _selectedCalendarDate = DateTime.Today;
        private ModelCopyEntry? _selectedModel;
        private LinkCopyEntry? _selectedLink;
        private string? _selectedRunTime;
        private string _loadedProfileName = string.Empty;
        private bool _suppressProfileSelectionLoad;
        private bool _isProfileRenameMode;
        private bool _isActiveConfiguration;
        private List<string> _lastBatchSkipped = new List<string>();

        /// <summary>Имя профиля, загруженного с диска (для переименования и выбора из списка).</summary>
        public string LoadedProfileName => _loadedProfileName;

        /// <summary>Пока обновляется список профилей — не реагировать на SelectionChanged ComboBox.</summary>
        public bool SuppressProfileSelectionLoad => _suppressProfileSelectionLoad;

        /// <summary>
        /// Режим переименования профиля (кнопка «карандаш»): поле имени становится
        /// редактируемым. В обычном режиме ввод имени запрещён, поэтому случайный
        /// ввод не может автоматически выбрать другой профиль из списка.
        /// </summary>
        public bool IsProfileRenameMode
        {
            get => _isProfileRenameMode;
            set => SetProperty(ref _isProfileRenameMode, value);
        }

        /// <summary>Участвует в пакетном «Запуск активных конфигураций».</summary>
        public bool IsActiveConfiguration
        {
            get => _isActiveConfiguration;
            set => SetProperty(ref _isActiveConfiguration, value);
        }

        public ObservableCollection<string> ProfileNames { get; } = new ObservableCollection<string>();
        public ObservableCollection<ModelCopyEntry> Models { get; } = new ObservableCollection<ModelCopyEntry>();
        public ObservableCollection<LinkCopyEntry> Links { get; } = new ObservableCollection<LinkCopyEntry>();
        public ObservableCollection<string> RunTimes { get; } = new ObservableCollection<string>();
        public ObservableCollection<WeekDayOption> WeekDayOptions { get; } = new ObservableCollection<WeekDayOption>();

        /// <summary>Номер версии add-in из AssemblyVersion (например «v1.1.9»).</summary>
        public string AppVersionLabel { get; } = CopyFromRsnService.GetPluginVersionLabel();

        public string ProfileName
        {
            get => _profileName;
            set => SetProperty(ref _profileName, value);
        }

        public string SourceServer
        {
            get => _sourceServer;
            set => SetProperty(ref _sourceServer, value);
        }

        /// <summary>Использовать исходный сервер RSN для относительных путей из таблицы моделей.</summary>
        public bool UseSourceRevitServer
        {
            get => _useSourceRevitServer;
            set => SetProperty(ref _useSourceRevitServer, value);
        }

        public string TargetServer
        {
            get => _targetServer;
            set => SetProperty(ref _targetServer, value);
        }

        /// <summary>Использовать целевой сервер RSN для относительных путей из таблицы моделей.</summary>
        public bool UseTargetRevitServer
        {
            get => _useTargetRevitServer;
            set => SetProperty(ref _useTargetRevitServer, value);
        }

        public string LocalDownloadFolder
        {
            get => _localDownloadFolder;
            set
            {
                if (!SetProperty(ref _localDownloadFolder, value))
                    return;

                // Сразу синхронизируем runtime-профиль — иначе до Save/перезапуска
                // копирование и логи могут идти в прежнюю папку.
                if (CopyFromRsnRuntime.ActiveProfile != null)
                    CopyFromRsnRuntime.ActiveProfile.LocalDownloadFolder = value ?? string.Empty;

                CopyFromRsnLogger.SetPreferredFolder(value);
            }
        }

        public string RevitServerToolPath
        {
            get => _revitServerToolPath;
            set => SetProperty(ref _revitServerToolPath, value);
        }

        public bool RepathLinks
        {
            get => _repathLinks;
            set => SetProperty(ref _repathLinks, value);
        }

        public bool SuppressOpenWarnings
        {
            get => _suppressOpenWarnings;
            set => SetProperty(ref _suppressOpenWarnings, value);
        }

        public bool ScheduleEnabled
        {
            get => _scheduleEnabled;
            set => SetProperty(ref _scheduleEnabled, value);
        }

        public string NewRunTime
        {
            get => _newRunTime;
            set => SetProperty(ref _newRunTime, value);
        }

        public string StatusText
        {
            get => _statusText;
            set
            {
                if (SetProperty(ref _statusText, value))
                    CopyStatusCommand?.NotifyCanExecuteChanged();
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value))
                    NotifyCommandsCanExecuteChanged();
            }
        }

        public DateTime? SelectedCalendarDate
        {
            get => _selectedCalendarDate;
            set => SetProperty(ref _selectedCalendarDate, value);
        }

        public ModelCopyEntry? SelectedModel
        {
            get => _selectedModel;
            set
            {
                if (SetProperty(ref _selectedModel, value))
                {
                    RemoveModelCommand?.NotifyCanExecuteChanged();
                    CopySelectedModelCommand?.NotifyCanExecuteChanged();
                }
            }
        }

        public LinkCopyEntry? SelectedLink
        {
            get => _selectedLink;
            set
            {
                if (SetProperty(ref _selectedLink, value))
                {
                    RemoveLinkCommand?.NotifyCanExecuteChanged();
                    CopySelectedLinkCommand?.NotifyCanExecuteChanged();
                }
            }
        }

        public string? SelectedRunTime
        {
            get => _selectedRunTime;
            set
            {
                if (SetProperty(ref _selectedRunTime, value))
                    RemoveRunTimeCommand?.NotifyCanExecuteChanged();
            }
        }

        public string CalendarHint
        {
            get
            {
                if (!SelectedCalendarDate.HasValue)
                    return string.Empty;

                bool active = CopyFromRsnScheduleService.IsScheduledWeekDay(
                    SelectedCalendarDate.Value, BuildProfileFromUi());

                return active
                    ? "Запуск в: " + string.Join(", ", RunTimes)
                    : "В этот день недели запуск не запланирован.";
            }
        }

        public RelayCommand SaveProfileCommand { get; }
        public RelayCommand NewProfileCommand { get; }
        public RelayCommand DeleteProfileCommand { get; }
        public RelayCommand RenameProfileCommand { get; }
        public RelayCommand ImportCsvCommand { get; }
        public RelayCommand ExportCsvCommand { get; }
        public RelayCommand SwapSourceTargetCommand { get; }
        public RelayCommand AddModelCommand { get; }
        public RelayCommand RemoveModelCommand { get; }
        public RelayCommand CopySelectedModelCommand { get; }
        public RelayCommand AddLinkCommand { get; }
        public RelayCommand RemoveLinkCommand { get; }
        public RelayCommand CopySelectedLinkCommand { get; }
        public RelayCommand AddRunTimeCommand { get; }
        public RelayCommand RemoveRunTimeCommand { get; }
        public RelayCommand RunCurrentConfigCommand { get; }
        public RelayCommand RunActiveConfigsCommand { get; }
        public RelayCommand BrowseFolderCommand { get; }
        public RelayCommand BrowseToolPathCommand { get; }
        public RelayCommand<ModelCopyEntry> BrowseModelSourcePathCommand { get; }
        public RelayCommand<ModelCopyEntry> BrowseModelTargetPathCommand { get; }
        public RelayCommand<LinkCopyEntry> BrowseLinkOldPathCommand { get; }
        public RelayCommand<LinkCopyEntry> BrowseLinkNewPathCommand { get; }
        public RelayCommand CopyStatusCommand { get; }
        public RelayCommand OpenLogsFolderCommand { get; }

        public CopyFromRsnViewModel(UIApplication uiApplication)
        {
            _uiApplication = uiApplication;
            _revitVersion = uiApplication.Application.VersionNumber;

            SaveProfileCommand = new RelayCommand(SaveProfile, () => !IsBusy);
            NewProfileCommand = new RelayCommand(CreateNewProfile, () => !IsBusy);
            DeleteProfileCommand = new RelayCommand(DeleteProfile, () => !IsBusy);
            RenameProfileCommand = new RelayCommand(ToggleProfileRenameMode, () => !IsBusy);
            ImportCsvCommand = new RelayCommand(ImportCsv, () => !IsBusy);
            ExportCsvCommand = new RelayCommand(ExportCsv, () => !IsBusy);
            SwapSourceTargetCommand = new RelayCommand(SwapSourceTarget, () => !IsBusy);
            AddModelCommand = new RelayCommand(() => Models.Add(new ModelCopyEntry()), () => !IsBusy);
            RemoveModelCommand = new RelayCommand(
                () => { if (SelectedModel != null) Models.Remove(SelectedModel); },
                () => !IsBusy && SelectedModel != null);
            CopySelectedModelCommand = new RelayCommand(CopySelectedModel, () => SelectedModel != null);
            AddLinkCommand = new RelayCommand(() => Links.Add(new LinkCopyEntry()), () => !IsBusy);
            RemoveLinkCommand = new RelayCommand(
                () => { if (SelectedLink != null) Links.Remove(SelectedLink); },
                () => !IsBusy && SelectedLink != null);
            CopySelectedLinkCommand = new RelayCommand(CopySelectedLink, () => SelectedLink != null);
            AddRunTimeCommand = new RelayCommand(AddRunTime, () => !IsBusy);
            RemoveRunTimeCommand = new RelayCommand(RemoveRunTime, () => !IsBusy && SelectedRunTime != null);
            RunCurrentConfigCommand = new RelayCommand(RunCurrentConfig, () => !IsBusy);
            RunActiveConfigsCommand = new RelayCommand(RunActiveConfigs, () => !IsBusy);
            BrowseFolderCommand = new RelayCommand(BrowseFolder, () => !IsBusy);
            BrowseToolPathCommand = new RelayCommand(BrowseToolPath, () => !IsBusy);
            BrowseModelSourcePathCommand = new RelayCommand<ModelCopyEntry>(
                BrowseModelSourcePath, model => !IsBusy && model != null);
            BrowseModelTargetPathCommand = new RelayCommand<ModelCopyEntry>(
                BrowseModelTargetPath, model => !IsBusy && model != null);
            BrowseLinkOldPathCommand = new RelayCommand<LinkCopyEntry>(
                BrowseLinkOldPath, link => !IsBusy && link != null);
            BrowseLinkNewPathCommand = new RelayCommand<LinkCopyEntry>(
                BrowseLinkNewPath, link => !IsBusy && link != null);
            CopyStatusCommand = new RelayCommand(CopyStatus, () => !string.IsNullOrWhiteSpace(StatusText));
            OpenLogsFolderCommand = new RelayCommand(OpenLogsFolder);

            InitWeekDays();
            RefreshProfileList();
            LoadProfile(CopyFromRsnProfileStorage.LoadActiveProfile(_revitVersion).Name);

            CopyFromRsnLogger.Initialize(_revitVersion);
            CopyFromRsnLogger.SetPreferredFolder(LocalDownloadFolder);
            CopyFromRsnLogger.Info(
                "UI",
                "ViewModel создан. " + AppVersionLabel + ", Revit " + _revitVersion +
                ", загружен профиль «" + _loadedProfileName + "».");

            CopyFromRsnRuntime.StatusChanged += OnRuntimeStatusChanged;
            CopyFromRsnRuntime.RunCompleted += OnRunCompleted;
        }

        public void Detach()
        {
            CopyFromRsnLogger.Info(
                "UI",
                "Detach окна: остановка таймера расписания, отписка от runtime-событий.");
            StopScheduleTimer();
            CopyFromRsnRuntime.StatusChanged -= OnRuntimeStatusChanged;
            CopyFromRsnRuntime.RunCompleted -= OnRunCompleted;
            _uiDispatcher = null;
        }

        public void AttachUiDispatcher(Dispatcher dispatcher)
        {
            _uiDispatcher = dispatcher;
            CopyFromRsnLogger.TryRegisterDispatcherHandler();
            // Таймер расписания — на диспетчере окна (локальные часы ПК)
            StartScheduleTimer();
        }

        /// <summary>
        /// Опрос расписания по часам ПК (DateTime.Now), пока окно открыто.
        /// Revit Idling для этого не используем — он часто не вызывается вовремя.
        /// </summary>
        private void StartScheduleTimer()
        {
            StopScheduleTimer();

            if (_uiDispatcher == null)
                return;

            _scheduleTimer = new DispatcherTimer(DispatcherPriority.Background, _uiDispatcher)
            {
                Interval = CopyFromRsnScheduleService.CheckIntervalValue
            };
            _scheduleTimer.Tick += OnScheduleTimerTick;
            _scheduleTimer.Start();

            CopyFromRsnProfile snapshot = BuildProfileFromUi();
            CopyFromRsnLogger.Info(
                "Schedule",
                "Таймер расписания запущен (интервал " +
                CopyFromRsnScheduleService.CheckIntervalValue.TotalSeconds.ToString("0") +
                " с). " + CopyFromRsnScheduleService.FormatScheduleSummary(snapshot));
        }

        private void StopScheduleTimer()
        {
            if (_scheduleTimer == null)
                return;

            _scheduleTimer.Stop();
            _scheduleTimer.Tick -= OnScheduleTimerTick;
            _scheduleTimer = null;
            CopyFromRsnLogger.Info("Schedule", "Таймер расписания остановлен.");
        }

        private void OnScheduleTimerTick(object? sender, EventArgs e)
        {
            try
            {
                CopyFromRsnProfile scheduleProfile = BuildProfileFromUi();
                DateTime now = DateTime.Now; // локальное время компьютера

                // Heartbeat даже при выключенном флаге — видно, что окно «живо»
                CopyFromRsnLogger.ScheduleHeartbeat(
                    "Проверка расписания " + now.ToString("yyyy-MM-dd HH:mm:ss") +
                    ". IsBusy=" + IsBusy +
                    ", Runtime.IsRunning=" + CopyFromRsnRuntime.IsRunning +
                    ". " + CopyFromRsnScheduleService.FormatScheduleSummary(scheduleProfile));

                // Расписание только при включённом флаге и когда копирование не идёт
                if (!ScheduleEnabled)
                    return;

                if (IsBusy || CopyFromRsnRuntime.IsRunning)
                {
                    DateTime? busyDue = CopyFromRsnScheduleService.GetDueScheduledRun(now, scheduleProfile);
                    if (busyDue.HasValue)
                    {
                        CopyFromRsnLogger.ScheduleSkipOnce(
                            "ui-busy:" + busyDue.Value.ToString("O"),
                            "Слот " + busyDue.Value.ToString("yyyy-MM-dd HH:mm") +
                            " отложен: IsBusy=" + IsBusy +
                            ", IsRunning=" + CopyFromRsnRuntime.IsRunning + ".");
                    }

                    return;
                }

                DateTime? due = CopyFromRsnScheduleService.GetDueScheduledRun(now, scheduleProfile);
                if (!due.HasValue)
                    return;

                if (CopyFromRsnScheduleService.ReadLastScheduledRun(scheduleProfile) >= due.Value)
                    return;

                // По слоту — тот же пакет, что у кнопки «Запуск активных конфигураций».
                List<CopyFromRsnProfile> profiles = CollectActiveProfiles(out List<string> skipped);
                if (profiles.Count == 0)
                {
                    CopyFromRsnService.ValidateProfile(scheduleProfile);
                    profiles.Add(scheduleProfile);
                    CopyFromRsnLogger.Info(
                        "Schedule",
                        "Активных конфигураций нет — для слота будет текущий профиль «" +
                        scheduleProfile.Name + "».");
                }
                else
                {
                    CopyFromRsnLogger.Info(
                        "Schedule",
                        "Для слота собрано активных конфигураций: " + profiles.Count +
                        (skipped.Count > 0 ? ", пропущено: " + skipped.Count : "") + ".");
                }

                string? message = CopyFromRsnScheduleService.TryRaiseDueRun(
                    scheduleProfile, profiles, now);
                if (message == null)
                    return;

                IsBusy = true;
                _lastBatchSkipped = new List<string>(skipped);
                string start = message;
                if (skipped.Count > 0)
                    start += " Пропущено: " + skipped.Count + ".";
                BeginConsoleSession(start);
                foreach (string item in skipped)
                {
                    AppendConsole(item, isError: true);
                    CopyFromRsnService.LogStatic(
                        scheduleProfile.LocalDownloadFolder,
                        "Пропущена конфигурация — " + item,
                        isError: true);
                }
            }
            catch (Exception ex)
            {
                // Показываем причину один раз на слот (без спама каждый тик — state ещё не записан,
                // поэтому при постоянной ошибке валидации будет повторяться; это ожидаемо)
                CopyFromRsnLogger.Error("Schedule", "Ошибка тика таймера расписания.", ex);
                AppendConsole("Расписание: " + ex.Message, isError: true);
            }
        }

        private void InitWeekDays()
        {
            WeekDayOptions.Clear();
            WeekDayOptions.Add(new WeekDayOption(1, "Пн"));
            WeekDayOptions.Add(new WeekDayOption(2, "Вт"));
            WeekDayOptions.Add(new WeekDayOption(3, "Ср"));
            WeekDayOptions.Add(new WeekDayOption(4, "Чт"));
            WeekDayOptions.Add(new WeekDayOption(5, "Пт"));
            WeekDayOptions.Add(new WeekDayOption(6, "Сб"));
            WeekDayOptions.Add(new WeekDayOption(0, "Вс"));
        }

        private void RefreshProfileList()
        {
            // Clear у ItemsSource сбрасывает Text у ComboBox (TwoWay) — сохраняем имя
            string keepName = ProfileName;
            _suppressProfileSelectionLoad = true;
            try
            {
                ProfileNames.Clear();
                foreach (string name in CopyFromRsnProfileStorage.ListProfileNames(_revitVersion))
                    ProfileNames.Add(name);

                if (!string.IsNullOrWhiteSpace(keepName))
                    ProfileName = keepName;
            }
            finally
            {
                _suppressProfileSelectionLoad = false;
            }
        }

        public void LoadProfile(string profileName)
        {
            var profile = CopyFromRsnProfileStorage.LoadProfile(_revitVersion, profileName);
            _loadedProfileName = profileName;
            IsProfileRenameMode = false;
            ApplyProfileToUi(profile);
            OnPropertyChanged(nameof(CalendarHint));
        }

        /// <summary>
        /// Кнопка «карандаш»: включает/выключает режим переименования профиля.
        /// При выходе из режима без сохранения имя возвращается к загруженному.
        /// </summary>
        private void ToggleProfileRenameMode()
        {
            IsProfileRenameMode = !IsProfileRenameMode;
            if (IsProfileRenameMode)
            {
                StatusText = "Режим переименования: измените имя и нажмите «Сохранить».";
            }
            else if (!string.IsNullOrWhiteSpace(_loadedProfileName))
            {
                ProfileName = _loadedProfileName;
            }
        }

        private void ApplyProfileToUi(CopyFromRsnProfile profile)
        {
            ProfileName = profile.Name;
            IsActiveConfiguration = profile.IsActiveConfiguration;
            SourceServer = profile.SourceServer;
            UseSourceRevitServer = profile.UseSourceRevitServer;
            TargetServer = profile.TargetServer;
            UseTargetRevitServer = profile.UseTargetRevitServer;
            LocalDownloadFolder = profile.LocalDownloadFolder;
            RevitServerToolPath = string.IsNullOrWhiteSpace(profile.RevitServerToolPath)
                ? CopyFromRsnProfileStorage.GetDefaultRevitServerToolPath(_revitVersion)
                : profile.RevitServerToolPath;
            RepathLinks = profile.RepathLinks;
            SuppressOpenWarnings = profile.SuppressOpenWarnings;
            ScheduleEnabled = profile.ScheduleEnabled;

            Models.Clear();
            foreach (ModelCopyEntryData model in profile.Models)
                Models.Add(ModelCopyEntry.FromData(model));

            Links.Clear();
            foreach (LinkCopyEntryData link in profile.Links)
                Links.Add(LinkCopyEntry.FromData(link));

            RunTimes.Clear();
            foreach (string time in profile.RunTimes)
                RunTimes.Add(time);

            foreach (WeekDayOption option in WeekDayOptions)
                option.IsSelected = profile.WeekDays.Contains(option.DayOfWeek);
        }

        private CopyFromRsnProfile BuildProfileFromUi()
        {
            // TextBox по умолчанию пишет в source только на LostFocus —
            // при «Сохранить»/«Запустить» без ухода с поля уходил старый путь.
            CommitPendingTextEdits();

            var profile = new CopyFromRsnProfile
            {
                Name = ProfileName,
                IsActiveConfiguration = IsActiveConfiguration,
                SourceServer = SourceServer,
                UseSourceRevitServer = UseSourceRevitServer,
                TargetServer = TargetServer,
                UseTargetRevitServer = UseTargetRevitServer,
                LocalDownloadFolder = LocalDownloadFolder,
                RevitServerToolPath = RevitServerToolPath,
                RepathLinks = RepathLinks,
                SuppressOpenWarnings = SuppressOpenWarnings,
                ScheduleEnabled = ScheduleEnabled,
                Models = Models.Select(m => m.ToData()).ToList(),
                Links = Links.Select(l => l.ToData()).ToList(),
                RunTimes = RunTimes.ToList(),
                WeekDays = WeekDayOptions.Where(d => d.IsSelected).Select(d => d.DayOfWeek).ToList()
            };

            return CopyFromRsnProfileStorage.Normalize(profile);
        }

        /// <summary>Сбрасывает несохранённый ввод из сфокусированного TextBox в свойства ViewModel.</summary>
        private static void CommitPendingTextEdits()
        {
            if (Keyboard.FocusedElement is not System.Windows.Controls.TextBox textBox)
                return;

            textBox.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        }

        private void SaveProfile()
        {
            string newName = (ProfileName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(newName))
            {
                MessageBox.Show("Укажите имя профиля.", "SP CopyFromRSN");
                return;
            }

            var profile = BuildProfileFromUi();
            profile.Name = newName;
            CopyFromRsnProfileStorage.SaveProfile(_revitVersion, profile);

            // При переименовании удаляем старый файл профиля
            if (!string.IsNullOrWhiteSpace(_loadedProfileName) &&
                !string.Equals(_loadedProfileName, newName, StringComparison.OrdinalIgnoreCase) &&
                CopyFromRsnProfileStorage.ListProfileNames(_revitVersion)
                    .Any(n => string.Equals(n, _loadedProfileName, StringComparison.OrdinalIgnoreCase)))
            {
                CopyFromRsnProfileStorage.DeleteProfile(_revitVersion, _loadedProfileName);
            }

            _loadedProfileName = newName;
            ProfileName = newName;
            IsProfileRenameMode = false;
            CopyFromRsnProfileStorage.SetActiveProfile(_revitVersion, profile.Name);
            CopyFromRsnRuntime.ActiveProfile = profile;
            RefreshProfileList();
            StatusText = "Профиль сохранён: " + profile.Name;
        }

        private void CreateNewProfile()
        {
            string baseName = "Новый профиль";
            int index = 1;
            string name = baseName;
            while (ProfileNames.Contains(name))
            {
                index++;
                name = baseName + " " + index;
            }

            var profile = CopyFromRsnProfileStorage.CreateDefaultProfile(_revitVersion);
            profile.Name = name;
            _loadedProfileName = string.Empty;
            ApplyProfileToUi(profile);
            // Новому профилю сразу даём режим переименования, чтобы задать имя
            IsProfileRenameMode = true;
            StatusText = "Создан новый профиль. Укажите имя и сохраните.";
        }

        private void DeleteProfile()
        {
            if (string.IsNullOrWhiteSpace(ProfileName))
                return;

            if (MessageBox.Show(
                    "Удалить профиль «" + ProfileName + "»?",
                    "SP CopyFromRSN",
                    MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            CopyFromRsnProfileStorage.DeleteProfile(_revitVersion, ProfileName);
            RefreshProfileList();

            if (ProfileNames.Count > 0)
                LoadProfile(ProfileNames[0]);
            else
            {
                IsProfileRenameMode = false;
                ApplyProfileToUi(CopyFromRsnProfileStorage.CreateDefaultProfile(_revitVersion));
            }
        }

        private void ImportCsv()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "CSV файлы (*.csv)|*.csv|Все файлы (*.*)|*.*",
                Title = "Импорт списка моделей"
            };

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                var profile = BuildProfileFromUi();
                CopyFromRsnCsvIO.ImportModelsCsv(dialog.FileName, profile);
                ApplyProfileToUi(profile);

                string serverHint = string.IsNullOrWhiteSpace(profile.TargetServer)
                    ? ""
                    : " Целевой сервер: " + profile.TargetServer + ".";
                StatusText = "Модели импортированы из CSV." + serverHint;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка импорта CSV");
            }
        }

        private void ExportCsv()
        {
            // Имя файла по умолчанию — из текущего профиля
            string safeName = CopyFromRsnProfileStorage.SanitizeFileName(ProfileName);
            if (string.IsNullOrWhiteSpace(safeName))
                safeName = "RSN_Copy_Models";

            var dialog = new SaveFileDialog
            {
                Filter = "CSV файлы (*.csv)|*.csv",
                FileName = safeName + ".csv",
                Title = "Экспорт списка моделей"
            };

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                CopyFromRsnCsvIO.ExportModelsCsv(dialog.FileName, BuildProfileFromUi());
                StatusText = "Модели экспортированы в CSV.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка экспорта CSV");
            }
        }

        private void AddRunTime()
        {
            TimeSpan? parsed = CopyFromRsnScheduleService.ParseTime(NewRunTime);
            if (!parsed.HasValue)
            {
                MessageBox.Show("Введите время в формате ЧЧ:ММ.", "SP CopyFromRSN");
                return;
            }

            string formatted = parsed.Value.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            if (!RunTimes.Contains(formatted))
                RunTimes.Add(formatted);

            OnPropertyChanged(nameof(CalendarHint));
        }

        private void RemoveRunTime()
        {
            if (SelectedRunTime != null && RunTimes.Contains(SelectedRunTime))
                RunTimes.Remove(SelectedRunTime);

            OnPropertyChanged(nameof(CalendarHint));
        }

        private void RunCurrentConfig()
        {
            try
            {
                var profile = BuildProfileFromUi();
                CopyFromRsnService.ValidateProfile(profile);
                SaveProfile();

                IsBusy = true;
                _lastBatchSkipped.Clear();
                BeginConsoleSession("Запуск текущей конфигурации «" + profile.Name + "»...");
                CopyFromRsnLogger.Info(
                    "UI",
                    "Ручной запуск текущей конфигурации «" + profile.Name + "».");

                // ExternalEvent работает независимо от окна (окно безмодальное)
                CopyFromRsnApp.RaiseCopy(profile);
            }
            catch (Exception ex)
            {
                IsBusy = false;
                CopyFromRsnLogger.Error("UI", "Ошибка ручного запуска текущей конфигурации.", ex);
                AppendConsole(ex.Message, isError: true);
            }
        }

        private void RunActiveConfigs()
        {
            try
            {
                // Сначала сохраняем открытый профиль (в т.ч. галочку «Активная конфигурация»)
                SaveProfile();

                List<CopyFromRsnProfile> profiles = CollectActiveProfiles(out List<string> skipped);

                if (profiles.Count == 0)
                {
                    string hint = skipped.Count > 0
                        ? "Активные конфигурации не прошли проверку:\n" + string.Join("\n", skipped)
                        : "Нет активных конфигураций. Отметьте галочку «Активная конфигурация» и сохраните профили.";
                    MessageBox.Show(hint, "SP CopyFromRSN");
                    CopyFromRsnLogger.Warning("UI", hint.Replace(Environment.NewLine, " | "));
                    AppendConsole(hint, isError: true);
                    return;
                }

                IsBusy = true;
                _lastBatchSkipped = new List<string>(skipped);
                string start =
                    "Запуск активных конфигураций (" + profiles.Count + ")...";
                if (skipped.Count > 0)
                    start += " Пропущено: " + skipped.Count + ".";
                BeginConsoleSession(start);
                foreach (string item in skipped)
                {
                    AppendConsole(item, isError: true);
                    CopyFromRsnService.LogStatic(
                        LocalDownloadFolder,
                        "Пропущена конфигурация — " + item,
                        isError: true);
                }

                CopyFromRsnLogger.Info(
                    "UI",
                    "Ручной запуск активных конфигураций: " + profiles.Count +
                    ", пропущено: " + skipped.Count + ".");
                CopyFromRsnApp.RaiseCopy(profiles);
            }
            catch (Exception ex)
            {
                IsBusy = false;
                CopyFromRsnLogger.Error("UI", "Ошибка ручного запуска активных конфигураций.", ex);
                AppendConsole(ex.Message, isError: true);
            }
        }

        /// <summary>
        /// Собирает профили с галочкой «Активная конфигурация».
        /// Для открытого профиля берёт состояние из UI (включая несохранённые правки).
        /// </summary>
        private List<CopyFromRsnProfile> CollectActiveProfiles(out List<string> skipped)
        {
            skipped = new List<string>();
            var profiles = new List<CopyFromRsnProfile>();
            var diagnostics = new List<string>();
            CopyFromRsnProfile current = BuildProfileFromUi();
            bool currentConsidered = false;

            string openMatchKey = !string.IsNullOrWhiteSpace(_loadedProfileName)
                ? _loadedProfileName.Trim()
                : (current.Name ?? string.Empty).Trim();

            List<CopyFromRsnProfileStorage.ProfileFileEntry> files =
                CopyFromRsnProfileStorage.ListProfileFiles(_revitVersion);

            foreach (CopyFromRsnProfileStorage.ProfileFileEntry entry in files)
            {
                string name = entry.Name;
                bool isOpenProfile =
                    !currentConsidered &&
                    !string.IsNullOrWhiteSpace(openMatchKey) &&
                    string.Equals(name.Trim(), openMatchKey, StringComparison.OrdinalIgnoreCase);

                CopyFromRsnProfile profile;
                if (isOpenProfile)
                {
                    currentConsidered = true;
                    profile = current;
                }
                else
                {
                    if (!CopyFromRsnProfileStorage.TryLoadProfileFromFile(
                            entry.FilePath,
                            _revitVersion,
                            out CopyFromRsnProfile? loaded,
                            out string? loadError) ||
                        loaded == null)
                    {
                        string reason = "«" + name + "»: " + (loadError ?? "ошибка чтения файла профиля.");
                        skipped.Add(reason);
                        diagnostics.Add("«" + name + "»=ошибка загрузки (" + (loadError ?? "?") + ")");
                        continue;
                    }

                    profile = loaded;
                }

                if (!profile.IsActiveConfiguration)
                {
                    diagnostics.Add("«" + name + "»=неактивен" + (isOpenProfile ? " [UI]" : ""));
                    continue;
                }

                try
                {
                    CopyFromRsnService.ValidateProfile(profile);
                    profiles.Add(profile);
                    diagnostics.Add("«" + profile.Name + "»=АКТИВЕН" + (isOpenProfile ? " [UI]" : ""));
                }
                catch (Exception ex)
                {
                    skipped.Add("«" + profile.Name + "»: " + ex.Message);
                    diagnostics.Add("«" + profile.Name + "»=пропущен (" + ex.Message + ")");
                }
            }

            // Новый ещё не сохранённый профиль с галочкой «Активная»
            if (!currentConsidered && current.IsActiveConfiguration)
            {
                try
                {
                    CopyFromRsnService.ValidateProfile(current);
                    profiles.Add(current);
                    diagnostics.Add("«" + current.Name + "»=АКТИВЕН [новый UI]");
                }
                catch (Exception ex)
                {
                    skipped.Add("«" + current.Name + "»: " + ex.Message);
                    diagnostics.Add("«" + current.Name + "»=пропущен [новый UI] (" + ex.Message + ")");
                }
            }

            CopyFromRsnLogger.Info(
                "Profiles",
                "Сбор активных конфигураций (папка " +
                CopyFromRsnProfileStorage.GetConfigsFolder(_revitVersion) +
                ", файлов=" + files.Count +
                ", активных=" + profiles.Count +
                ", пропущено=" + skipped.Count + "): " +
                (diagnostics.Count > 0 ? string.Join("; ", diagnostics) : "(нет профилей)") + ".");

            return profiles;
        }

        /// <summary>
        /// Меняет местами исходный ↔ целевой: серверы, флаги Revit Server и пути в таблице моделей.
        /// </summary>
        private void SwapSourceTarget()
        {
            CommitPendingTextEdits();

            string server = SourceServer;
            SourceServer = TargetServer;
            TargetServer = server;

            bool useServer = UseSourceRevitServer;
            UseSourceRevitServer = UseTargetRevitServer;
            UseTargetRevitServer = useServer;

            foreach (ModelCopyEntry model in Models)
            {
                string path = model.SourcePath;
                model.SourcePath = model.TargetPath;
                model.TargetPath = path;
            }

            StatusText = "Исходный и целевой поменяны местами.";
        }

        private void CopySelectedModel()
        {
            if (SelectedModel == null)
                return;

            CopyTextToClipboard($"{SelectedModel.SourcePath}\t{SelectedModel.TargetPath}");
        }

        private void CopySelectedLink()
        {
            if (SelectedLink == null)
                return;

            CopyTextToClipboard($"{SelectedLink.ModelName}\t{SelectedLink.OldPath}\t{SelectedLink.NewPath}");
        }

        private void CopyStatus()
        {
            if (string.IsNullOrWhiteSpace(StatusText))
                return;

            CopyTextToClipboard(StatusText);
        }

        private void OpenLogsFolder()
        {
            try
            {
                string folder = string.IsNullOrWhiteSpace(LocalDownloadFolder)
                    ? @"C:\Temp\"
                    : LocalDownloadFolder.Trim();

                Directory.CreateDirectory(folder);
                string sessionFolder = CopyFromRsnLogger.GetSessionLogsFolder();
                Directory.CreateDirectory(sessionFolder);

                Process.Start(new ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true
                });

                // Сессионный журнал (старт/закрытие/расписание/краши) — отдельно в AppData
                if (!string.Equals(
                        Path.GetFullPath(folder).TrimEnd('\\', '/'),
                        Path.GetFullPath(sessionFolder).TrimEnd('\\', '/'),
                        StringComparison.OrdinalIgnoreCase))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = sessionFolder,
                        UseShellExecute = true
                    });
                }

                CopyFromRsnLogger.Info(
                    "UI",
                    "Открыты папки логов: работа=" + folder + ", сессия=" + sessionFolder);
            }
            catch (Exception ex)
            {
                CopyFromRsnLogger.Error("UI", "Не удалось открыть папку логов.", ex);
                AppendConsole("Не удалось открыть папку логов: " + ex.Message, isError: true);
            }
        }

        /// <summary>Начинает сессию консоли для нового запуска (очищает предыдущий вывод).</summary>
        private void BeginConsoleSession(string message)
        {
            StatusText = message ?? string.Empty;
            CopyStatusCommand.NotifyCanExecuteChanged();
        }

        /// <summary>
        /// Добавляет строку в консоль. Ошибки помечаются префиксом ERROR и не теряются
        /// при последующих статусных сообщениях.
        /// </summary>
        private void AppendConsole(string message, bool isError = false)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            string line = isError ? "ERROR: " + message.Trim() : message.Trim();
            if (string.IsNullOrWhiteSpace(StatusText))
                StatusText = line;
            else
                StatusText += Environment.NewLine + line;

            CopyStatusCommand.NotifyCanExecuteChanged();
        }

        private void CopyTextToClipboard(string text)
        {
            try
            {
                Clipboard.SetText(text);
                string previous = StatusText;
                StatusText = previous + Environment.NewLine + "Скопировано в буфер обмена.";
                var timer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1.5)
                };
                timer.Tick += (_, __) =>
                {
                    timer.Stop();
                    if (StatusText == previous + Environment.NewLine + "Скопировано в буфер обмена.")
                        StatusText = previous;
                };
                timer.Start();
            }
            catch
            {
                AppendConsole("Не удалось скопировать в буфер обмена.", isError: true);
            }
        }

        private void BrowseFolder()
        {
            using var dialog = new WinForms.FolderBrowserDialog
            {
                Description = "Папка для локальных копий моделей",
                SelectedPath = LocalDownloadFolder
            };

            if (dialog.ShowDialog() == WinForms.DialogResult.OK)
                LocalDownloadFolder = dialog.SelectedPath.EndsWith("\\")
                    ? dialog.SelectedPath
                    : dialog.SelectedPath + "\\";
        }

        private void BrowseToolPath()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "RevitServerTool.exe|RevitServerTool.exe|Все файлы (*.*)|*.*",
                Title = "Выберите RevitServerTool.exe"
            };

            if (dialog.ShowDialog() == true)
                RevitServerToolPath = dialog.FileName;
        }

        private void BrowseModelSourcePath(ModelCopyEntry? model)
        {
            if (model == null)
                return;

            string? path = BrowseRvtPath(
                "Выберите исходный файл модели",
                model.SourcePath,
                checkFileExists: true);
            if (path != null)
                model.SourcePath = path;
        }

        private void BrowseModelTargetPath(ModelCopyEntry? model)
        {
            if (model == null)
                return;

            // Целевой файл может ещё не существовать — не требуем наличия на диске.
            string? path = BrowseRvtPath(
                "Выберите целевой файл модели",
                model.TargetPath,
                checkFileExists: false);
            if (path != null)
                model.TargetPath = path;
        }

        private void BrowseLinkOldPath(LinkCopyEntry? link)
        {
            if (link == null)
                return;

            string? path = BrowseRvtPath(
                "Выберите старый путь связанного файла",
                link.OldPath,
                checkFileExists: false);
            if (path != null)
                link.OldPath = path;
        }

        private void BrowseLinkNewPath(LinkCopyEntry? link)
        {
            if (link == null)
                return;

            string? path = BrowseRvtPath(
                "Выберите новый путь связанного файла",
                link.NewPath,
                checkFileExists: false);
            if (path != null)
                link.NewPath = path;
        }

        /// <summary>
        /// Диалог выбора .rvt в проводнике Windows.
        /// Для RSN-путей пользователь по-прежнему может ввести путь вручную в ячейке.
        /// </summary>
        private static string? BrowseRvtPath(string title, string currentPath, bool checkFileExists)
        {
            var dialog = new OpenFileDialog
            {
                Title = title,
                Filter = "Revit models (*.rvt)|*.rvt|Все файлы (*.*)|*.*",
                CheckFileExists = checkFileExists,
                CheckPathExists = false
            };

            string? initialDirectory = TryGetInitialDirectory(currentPath);
            if (!string.IsNullOrWhiteSpace(initialDirectory))
                dialog.InitialDirectory = initialDirectory;

            string? fileName = TryGetFileName(currentPath);
            if (!string.IsNullOrWhiteSpace(fileName))
                dialog.FileName = fileName;

            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        private static string? TryGetInitialDirectory(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                    return null;

                string trimmed = path.Trim();
                if (File.Exists(trimmed))
                    return Path.GetDirectoryName(trimmed);

                if (Directory.Exists(trimmed))
                    return trimmed;

                string? directory = Path.GetDirectoryName(trimmed);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                    return directory;
            }
            catch
            {
                // Невалидный путь (например RSN://...) — стартуем из каталога по умолчанию.
            }

            return null;
        }

        private static string? TryGetFileName(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                    return null;

                string name = Path.GetFileName(path.Trim());
                return string.IsNullOrWhiteSpace(name) ? null : name;
            }
            catch
            {
                return null;
            }
        }

        private void OnRuntimeStatusChanged(string message, bool isError) =>
            DispatchUi(() =>
            {
                // Ошибки накапливаем сразу; обычный прогресс — одна текущая строка,
                // пока в консоли ещё нет ERROR (иначе дописываем прогресс ниже ошибок).
                if (isError)
                {
                    AppendConsole(message, isError: true);
                    return;
                }

                if (StatusText != null &&
                    StatusText.IndexOf("ERROR:", StringComparison.Ordinal) >= 0)
                {
                    AppendConsole(message, isError: false);
                    return;
                }

                StatusText = message ?? string.Empty;
                CopyStatusCommand.NotifyCanExecuteChanged();
            });

        private void OnRunCompleted(string result, bool isError) =>
            DispatchUi(() =>
            {
                IsBusy = false;
                // Итог Execute уже содержит блок «Ошибки: …» — показываем его целиком.
                string finalStatus = result ?? string.Empty;
                if (isError &&
                    finalStatus.IndexOf("ERROR:", StringComparison.Ordinal) < 0 &&
                    finalStatus.IndexOf("Ошибки:", StringComparison.Ordinal) < 0)
                {
                    finalStatus = "ERROR: " + finalStatus;
                }

                if (_lastBatchSkipped.Count > 0)
                {
                    finalStatus +=
                        Environment.NewLine + Environment.NewLine +
                        "Пропущенные конфигурации (" + _lastBatchSkipped.Count + "):" +
                        Environment.NewLine + string.Join(Environment.NewLine, _lastBatchSkipped);
                    _lastBatchSkipped.Clear();
                }

                StatusText = finalStatus;

                CopyFromRsnLogger.Write(
                    isError ? CopyFromRsnLogger.Level.Error : CopyFromRsnLogger.Level.Info,
                    "UI",
                    "RunCompleted: " + (StatusText ?? string.Empty).Replace(Environment.NewLine, " | "));

                CopyStatusCommand.NotifyCanExecuteChanged();
            });

        private void DispatchUi(Action action)
        {
            Dispatcher? dispatcher = _uiDispatcher ?? Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                action();
            else
                dispatcher.Invoke(action);
        }

        private void NotifyCommandsCanExecuteChanged()
        {
            SaveProfileCommand.NotifyCanExecuteChanged();
            NewProfileCommand.NotifyCanExecuteChanged();
            DeleteProfileCommand.NotifyCanExecuteChanged();
            RenameProfileCommand.NotifyCanExecuteChanged();
            ImportCsvCommand.NotifyCanExecuteChanged();
            ExportCsvCommand.NotifyCanExecuteChanged();
            SwapSourceTargetCommand.NotifyCanExecuteChanged();
            AddModelCommand.NotifyCanExecuteChanged();
            RemoveModelCommand.NotifyCanExecuteChanged();
            CopySelectedModelCommand.NotifyCanExecuteChanged();
            AddLinkCommand.NotifyCanExecuteChanged();
            RemoveLinkCommand.NotifyCanExecuteChanged();
            CopySelectedLinkCommand.NotifyCanExecuteChanged();
            AddRunTimeCommand.NotifyCanExecuteChanged();
            RemoveRunTimeCommand.NotifyCanExecuteChanged();
            RunCurrentConfigCommand.NotifyCanExecuteChanged();
            RunActiveConfigsCommand.NotifyCanExecuteChanged();
            BrowseFolderCommand.NotifyCanExecuteChanged();
            BrowseToolPathCommand.NotifyCanExecuteChanged();
            BrowseModelSourcePathCommand.NotifyCanExecuteChanged();
            BrowseModelTargetPathCommand.NotifyCanExecuteChanged();
            BrowseLinkOldPathCommand.NotifyCanExecuteChanged();
            BrowseLinkNewPathCommand.NotifyCanExecuteChanged();
            CopyStatusCommand.NotifyCanExecuteChanged();
            OpenLogsFolderCommand.NotifyCanExecuteChanged();
        }

    }
}
