using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.UI;
using SP_CopyFromRSN.Models;
using SP_CopyFromRSN.Services;

namespace SP_CopyFromRSN.Revit
{
    /// <summary>Запуск копирования в главном потоке Revit (расписание / UI).</summary>
    public sealed class CopyFromRsnExternalEventHandler : IExternalEventHandler
    {
        private readonly object _sync = new object();
        private List<CopyFromRsnProfile> _pendingProfiles = new List<CopyFromRsnProfile>();

        public void RequestRun(CopyFromRsnProfile profile) =>
            RequestRun(new[] { profile });

        public void RequestRun(IEnumerable<CopyFromRsnProfile> profiles)
        {
            lock (_sync)
            {
                _pendingProfiles = profiles
                    .Where(p => p != null)
                    .Select(p => p.Clone())
                    .ToList();
            }
        }

        public void Execute(UIApplication app)
        {
            List<CopyFromRsnProfile> profiles;
            lock (_sync)
            {
                profiles = _pendingProfiles;
                _pendingProfiles = new List<CopyFromRsnProfile>();
            }

            if (profiles.Count == 0)
            {
                CopyFromRsnLogger.Warning(
                    "ExternalEvent",
                    "Execute вызван без ожидающих профилей.");
                return;
            }

            CopyFromRsnLogger.Info(
                "ExternalEvent",
                "Execute: запуск " + profiles.Count + " конфигураций на потоке Revit.");

            try
            {
                // Пакет из одного или нескольких профилей — в одном вызове ExternalEvent
                CopyFromRsnRuntime.ExecuteCopyBatch(app, profiles);
            }
            catch (Exception ex)
            {
                // Сообщение уже передано через RaiseRunCompleted; дублируем в журнал на случай сбоя UI
                CopyFromRsnLogger.Error(
                    "ExternalEvent",
                    "Execute завершился исключением (уже отражено в RunCompleted).",
                    ex);
            }
        }

        public string GetName() => "SP CopyFromRSN";
    }
}
