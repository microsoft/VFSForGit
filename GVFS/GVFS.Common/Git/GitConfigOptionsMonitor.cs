#nullable enable

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace GVFS.Common.Git
{
    internal sealed class GitConfigOptionsMonitor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions> :
        GitConfigOptionsRegistration,
        IOptionsMonitor<TOptions>,
        IOptionsFactory<TOptions>,
        IOptionsChangeTokenSource<TOptions>
        where TOptions : class
    {
        private readonly string[] _names;
        private readonly Func<GitConfigSnapshot?, string?, TOptions>? _loadInitial;
        private readonly TryParseOptions _parse;
        private readonly Func<string, TOptions>? _createFailureValue;
        private readonly Func<TOptions, TOptions, bool> _valuesEqual;
        private readonly Action<TOptions>? _onReload;
        private readonly Lock _gate = new Lock();
        private readonly OptionsCache<TOptions> _cache = new OptionsCache<TOptions>();
        private CancellationTokenSource _changed = new CancellationTokenSource();
        private CancellationTokenSource? _pendingNotification;
        private OptionsMonitor<TOptions>? _monitor;
        private TOptions _accepted;
        private TOptions? _candidate;
        private Action<Type, string, string>? _reportFailure;
        private Action<Type>? _clearFailure;

        internal GitConfigOptionsMonitor(
            string[] names,
            TOptions defaults,
            TryParseOptions parse,
            Func<TOptions, TOptions, bool> valuesEqual,
            Action<TOptions>? onReload = null)
            : this(names, defaults, null, parse, valuesEqual, onReload)
        {
        }

        internal GitConfigOptionsMonitor(
            string[] names,
            TOptions defaults,
            Func<GitConfigSnapshot?, string?, TOptions>? loadInitial,
            TryParseOptions parse,
            Func<TOptions, TOptions, bool> valuesEqual,
            Action<TOptions>? onReload = null)
            : this(names, defaults, loadInitial, parse, valuesEqual, onReload, createFailureValue: null)
        {
        }

        /// <param name="createFailureValue">
        /// Creates the value to publish when the configuration is invalid or cannot be read, from
        /// the error. Null keeps the last accepted value instead. Invalid values are reported either way.
        /// </param>
        internal GitConfigOptionsMonitor(
            string[] names,
            TOptions defaults,
            Func<GitConfigSnapshot?, string?, TOptions>? loadInitial,
            TryParseOptions parse,
            Func<TOptions, TOptions, bool> valuesEqual,
            Action<TOptions>? onReload,
            Func<string, TOptions>? createFailureValue)
        {
            ArgumentNullException.ThrowIfNull(names);
            ArgumentNullException.ThrowIfNull(defaults);
            ArgumentNullException.ThrowIfNull(parse);
            ArgumentNullException.ThrowIfNull(valuesEqual);
            this._names = (string[])names.Clone();
            this._accepted = defaults;
            this._loadInitial = loadInitial;
            this._parse = parse;
            this._valuesEqual = valuesEqual;
            this._onReload = onReload;
            this._createFailureValue = createFailureValue;
        }

        internal delegate bool TryParseOptions(GitConfigSnapshot snapshot, out TOptions options, out string? error);

        internal override IReadOnlyList<string> Names => this._names;
        internal override Type OptionsType => typeof(TOptions);
        public TOptions CurrentValue => this.Monitor.CurrentValue;
        string IOptionsChangeTokenSource<TOptions>.Name => Options.DefaultName;

        private OptionsMonitor<TOptions> Monitor =>
            this._monitor ?? throw new InvalidOperationException("The options provider is not initialized.");

        public TOptions Get(string? name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("Git configuration options do not support named values.", nameof(name));
            }

            return this.Monitor.Get(name);
        }

        public IDisposable? OnChange(Action<TOptions, string?> listener)
        {
            ArgumentNullException.ThrowIfNull(listener);
            return this.Monitor.OnChange((value, name) => this.Notify(() => listener(value, name)));
        }

        TOptions IOptionsFactory<TOptions>.Create(string name) => Volatile.Read(ref this._accepted);

        IChangeToken IOptionsChangeTokenSource<TOptions>.GetChangeToken()
        {
            lock (this._gate)
            {
                return new CancellationChangeToken(this._changed.Token);
            }
        }

        internal override void Initialize(
            GitConfigSnapshot? snapshot,
            string? error,
            Action<Type, string, string> reportFailure,
            Action<Type> clearFailure)
        {
            this._reportFailure = reportFailure;
            this._clearFailure = clearFailure;
            try
            {
                if (this._loadInitial != null)
                {
                    TOptions value = this._loadInitial(snapshot, error);
                    ArgumentNullException.ThrowIfNull(value);
                    this._accepted = value;
                }
                else
                {
                    if (snapshot != null)
                    {
                        if (this._parse(snapshot, out TOptions value, out string? parseError))
                        {
                            ArgumentNullException.ThrowIfNull(value);
                            this._accepted = value;
                        }
                        else
                        {
                            parseError = parseError ?? "The options value is invalid.";
                            reportFailure(this.OptionsType, "Initialize", parseError);
                            this.AcceptFailureValue(parseError);
                        }
                    }
                    else
                    {
                        this.AcceptFailureValue(error ?? "The Git configuration read failed.");
                    }

                    this._onReload?.Invoke(this._accepted);
                }
            }
            catch (Exception e)
            {
                this.Report("Initialize", e);
            }

            this._monitor = new OptionsMonitor<TOptions>(
                this, new IOptionsChangeTokenSource<TOptions>[] { this }, this._cache);
        }

        internal override void Prepare(GitConfigSnapshot snapshot)
        {
            this._candidate = null;
            try
            {
                if (!this._parse(snapshot, out TOptions value, out string? error))
                {
                    error = error ?? "The options value is invalid.";
                    this._reportFailure!(this.OptionsType, "Parse", error);
                    this.PrepareFailureValue(error);
                    return;
                }

                ArgumentNullException.ThrowIfNull(value);
                bool equal = this._valuesEqual(this._accepted, value);
                this._clearFailure!(this.OptionsType);
                if (!equal)
                {
                    this._candidate = value;
                }
            }
            catch (Exception e)
            {
                this.Report("Parse", e);
            }
        }

        internal override void PrepareReadFailure(string error)
        {
            this._candidate = null;
            try
            {
                this.PrepareFailureValue(error);
            }
            catch (Exception e)
            {
                this.Report("Parse", e);
            }
        }

        internal override bool Commit()
        {
            if (this._candidate == null)
            {
                return false;
            }

            lock (this._gate)
            {
                CancellationTokenSource next = new CancellationTokenSource();
                this._pendingNotification = this._changed;
                this._changed = next;
                Volatile.Write(ref this._accepted, this._candidate);
                this._candidate = null;
                this._cache.TryRemove(Options.DefaultName);
            }

            return true;
        }

        internal override void NotifyChanges()
        {
            CancellationTokenSource? notification = Interlocked.Exchange(ref this._pendingNotification, null);
            if (notification == null)
            {
                return;
            }

            using (notification)
            {
                this.Notify(notification.Cancel);
            }

            if (this._onReload != null)
            {
                this.Notify(() => this._onReload(this._accepted));
            }
        }

        public override void Dispose()
        {
            this._monitor?.Dispose();
            this._pendingNotification?.Dispose();
            this._changed.Dispose();
        }

        private void Notify(Action listener)
        {
            try
            {
                listener();
            }
            catch (Exception e)
            {
                this.Report("Observer", e);
            }
        }

        private void Report(string category, Exception error)
        {
            this._reportFailure!(this.OptionsType, category, GitConfigOptionsProvider.DescribeException(error));
        }

        private void AcceptFailureValue(string error)
        {
            if (this._createFailureValue != null)
            {
                TOptions value = this._createFailureValue(error);
                ArgumentNullException.ThrowIfNull(value);
                this._accepted = value;
            }
        }

        private void PrepareFailureValue(string error)
        {
            if (this._createFailureValue == null)
            {
                return;
            }

            TOptions value = this._createFailureValue(error);
            ArgumentNullException.ThrowIfNull(value);
            if (!this._valuesEqual(this._accepted, value))
            {
                this._candidate = value;
            }
        }
    }
}
