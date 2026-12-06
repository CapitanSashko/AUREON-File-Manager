using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Explorer
{
    internal enum JobState { Queued, Running, Paused, Done, Failed, Cancelled }

    // Одне завдання черги: збережена робота, що виконується, та її стан
    internal sealed class TransferJob
    {
        public int Id;
        public string Title = "";
        public JobState State = JobState.Queued;
        public DateTime Finished;
        public OperationProgress Last = new();
        public double Speed;                 // згладжена швидкість, байт/с
        public OperationReport Report;
        public bool IsRetry;
        public bool Cancelling;

        internal Func<FileOperations, Task<OperationReport>> Work;
        internal FileOperations Ops;
        internal CancellationTokenSource Cts;
        internal Task<OperationReport> WorkTask;
        internal readonly TaskCompletionSource<OperationReport> Completion = new();
        internal long PrevDone, PrevMs;

        public bool IsActive => State is JobState.Queued or JobState.Running or JobState.Paused;
        public bool IsFinished => !IsActive;
    }

    // Фонова черга передач. Усе, окрім самої роботи, виконується в UI-потоці.
    internal sealed class TransferQueue
    {
        private readonly Form owner;
        private readonly List<TransferJob> jobs = new();
        private readonly object conflictGate = new();
        private readonly System.Windows.Forms.Timer tick = new() { Interval = 500 };
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private int nextId = 1;
        private int maxParallel = 1;

        public IReadOnlyList<TransferJob> Jobs => jobs;
        public int ActiveCount => jobs.Count(j => j.IsActive);

        public event Action Changed;
        public event Action<TransferJob, OperationReport> RetryCompleted;

        public int MaxParallel
        {
            get => maxParallel;
            set
            {
                maxParallel = Math.Clamp(value, 1, 3);
                Changed?.Invoke();
                Pump();
            }
        }

        public TransferQueue(Form owner)
        {
            this.owner = owner;
            tick.Tick += (s, e) => Sample();
            tick.Start();
        }

        // Ставить роботу в чергу; завдання завершується, коли виконано (як і раніше, можна робити await)
        public Task<OperationReport> Enqueue(string title, Func<FileOperations, Task<OperationReport>> work)
        {
            var job = new TransferJob { Id = nextId++, Title = title, Work = work };
            jobs.Add(job);
            Changed?.Invoke();
            Pump();
            return job.Completion.Task;
        }

        private static OperationReport CancelledReport()
        {
            var r = new OperationReport();
            r.Cancelled = true;
            return r;
        }

        private void Pump()
        {
            while (jobs.Count(j => j.State is JobState.Running or JobState.Paused) < maxParallel)
            {
                var next = jobs.FirstOrDefault(j => j.State == JobState.Queued);
                if (next == null) break;
                Start(next);
            }
        }

        private void Start(TransferJob job)
        {
            job.State = JobState.Running;
            job.Cts = new CancellationTokenSource();
            job.PrevMs = clock.ElapsedMilliseconds;
            job.PrevDone = 0;

            var progress = new Progress<OperationProgress>(p =>   // створено в UI-потоці
            {
                job.Last = p;
                Changed?.Invoke();
            });

            job.Ops = new FileOperations(progress, job.Cts.Token, AskConflict) { SkipIdentical = job.IsRetry };

            try { job.WorkTask = job.Work(job.Ops); }
            catch (Exception ex)
            {
                var r = new OperationReport();
                r.Failed++;
                r.Errors.Add(ex.Message);
                job.WorkTask = Task.FromResult(r);
            }

            _ = Complete(job);
            Changed?.Invoke();
        }

        private async Task Complete(TransferJob job)
        {
            OperationReport report;
            try { report = await job.WorkTask; }
            catch (Exception ex)
            {
                report = new OperationReport();
                report.Failed++;
                report.Errors.Add(ex.Message);
            }

            job.Report = report;
            job.Finished = DateTime.Now;
            job.Speed = 0;
            job.State = report.Cancelled ? JobState.Cancelled : report.Failed > 0 ? JobState.Failed : JobState.Done;

            try { job.Cts?.Dispose(); } catch { }

            job.Completion.TrySetResult(report);   // продовжуються виклики, що очікують (оновлення панелей тощо)
            Changed?.Invoke();
            Pump();

            if (job.IsRetry) RetryCompleted?.Invoke(job, report);
        }

        // Викликається з фонового потоку: по одному питанню за раз
        private ConflictDecision AskConflict(ConflictInfo info)
        {
            lock (conflictGate)
            {
                ConflictDecision decision = null;
                owner.Invoke(new Action(() => decision = ConflictDialog.Ask(owner, info)));
                return decision;
            }
        }

        // ---------- керування ----------

        public void Pause(TransferJob job)
        {
            if (job.State != JobState.Running) return;
            job.Ops?.Pause();
            job.State = JobState.Paused;
            Changed?.Invoke();
        }

        public void Resume(TransferJob job)
        {
            if (job.State != JobState.Paused) return;
            job.Ops?.Resume();
            job.State = JobState.Running;
            Changed?.Invoke();
        }

        public void Cancel(TransferJob job)
        {
            if (job.State == JobState.Queued)
            {
                job.State = JobState.Cancelled;
                job.Finished = DateTime.Now;
                job.Report = CancelledReport();
                job.Completion.TrySetResult(job.Report);
                Changed?.Invoke();
                return;
            }

            if (job.State is JobState.Running or JobState.Paused)
            {
                job.Cancelling = true;
                job.Ops?.Resume();      // розбудити, якщо на паузі
                job.Cts?.Cancel();
                Changed?.Invoke();
            }
        }

        public void Remove(TransferJob job)
        {
            if (!job.IsFinished) return;
            jobs.Remove(job);
            Changed?.Invoke();
        }

        public void ClearFinished()
        {
            jobs.RemoveAll(j => j.IsFinished);
            Changed?.Invoke();
        }

        // Повторний запуск невдалого/скасованого завдання (докачка працює сама)
        public void Retry(TransferJob old)
        {
            if (old.Work == null || !old.IsFinished) return;

            var job = new TransferJob { Id = nextId++, Title = old.Title, Work = old.Work, IsRetry = true };
            jobs.Remove(old);
            jobs.Add(job);
            Changed?.Invoke();
            Pump();
        }

        // Для виходу з програми: скасувати все й коротко почекати завершення (щоб прибрати недописані файли)
        public void CancelAllAndWait(int timeoutMs)
        {
            var tasks = new List<Task>();

            foreach (var j in jobs.ToList())
            {
                if (j.State == JobState.Queued)
                {
                    j.State = JobState.Cancelled;
                    j.Report = CancelledReport();
                    j.Completion.TrySetResult(j.Report);
                }
                else if (j.State is JobState.Running or JobState.Paused)
                {
                    j.Ops?.Resume();
                    j.Cts?.Cancel();
                    if (j.WorkTask != null) tasks.Add(j.WorkTask);
                }
            }

            try { Task.WaitAll(tasks.ToArray(), timeoutMs); } catch { }
        }

        // Раз на півсекунди: швидкість, автоприбирання успішних завдань
        private void Sample()
        {
            long now = clock.ElapsedMilliseconds;
            bool changed = false;

            foreach (var j in jobs.ToList())
            {
                if (j.State is JobState.Running or JobState.Paused)
                {
                    double dt = Math.Max(0.001, (now - j.PrevMs) / 1000.0);
                    double v = j.State == JobState.Running && j.Last.ByBytes
                        ? Math.Max(0, (j.Last.Done - j.PrevDone) / dt) : 0;

                    j.PrevDone = j.Last.Done;
                    j.PrevMs = now;
                    j.Speed = j.State == JobState.Paused ? 0 : (j.Speed <= 0 ? v : j.Speed * 0.7 + v * 0.3);
                    changed = true;
                }
                else if (j.State == JobState.Done && AppSettings.Current.AutoRemoveSeconds > 0 &&
          (DateTime.Now - j.Finished).TotalSeconds > AppSettings.Current.AutoRemoveSeconds)
                {
                    jobs.Remove(j);
                    changed = true;
                }
            }

            if (changed) Changed?.Invoke();
        }
    }
}