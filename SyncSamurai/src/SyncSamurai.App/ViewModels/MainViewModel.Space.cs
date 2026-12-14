using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.App.Views;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;
using SyncSamurai.Core.State;
using SyncSamurai.Receiver;

using SyncSamurai.Protocol;

namespace SyncSamurai.App.ViewModels;

/// <summary>Free and required space, speed and per-file progress.</summary>
public sealed partial class MainViewModel
{
    // ---------------- free and required space, per-file percentage ----------------

    private (long Free, long Total)? _leftDisk, _rightDisk;
    private JobDefinition? _spaceJob;           // whose disks _leftDisk/_rightDisk describe
    private bool _readingSpace;

    private void ReadFreeSpace()
    {
        if (_readingSpace || Selected?.Job is not { } job) return;
        _readingSpace = true;
        string l = job.LeftPath, r = job.RightPath;
        Task.Run(() => (DiskSpace.Get(l), DiskSpace.Get(r))).ContinueWith(t =>
        {
            _readingSpace = false;
            if (Selected?.Job != job) { ReadFreeSpace(); return; }   // another job was picked meanwhile
            (_leftDisk, _rightDisk) = t.Result;
            _spaceJob = job;
            UpdateSpaceText();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>"12 GB free of 100 GB · Required: 3 GB" under each side. Required shows once an Analyze (or Sync) knows what
    /// has to be copied, and counts down while syncing.</summary>
    private void UpdateSpaceText()
    {
        if (_spaceJob is null || Selected?.Job != _spaceJob) return;
        long? left = null, right = null;
        if (IsBusy && Selected == _runningJob && _runPlan is not null)
        {
            left = Math.Max(0, _needLeft - _doneLeft - CopyingTo(Side.Left));
            right = Math.Max(0, _needRight - _doneRight - CopyingTo(Side.Right));
        }
        else if (Selected is { AnalysisIsFresh: true, Analysis: { } analysis })
            (left, right) = (Needed(analysis.Plan, Side.Left), Needed(analysis.Plan, Side.Right));
        LeftSpace = SpaceText(_leftDisk, left);
        RightSpace = SpaceText(_rightDisk, right);
        LeftSpaceShort = _leftDisk is { } l && left > l.Free;
        RightSpaceShort = _rightDisk is { } r && right > r.Free;
    }

    private static long Needed(SyncPlan plan, Side side)
    {
        long sum = 0;
        foreach (var a in plan.Actions)
            if (a.Kind == ActionKind.Copy && a.Target == side) sum += a.Bytes;
        return sum;
    }

    private static string SpaceText((long Free, long Total)? s, long? required)
    {
        string text = s is { } v ? $"Free: {Fmt.Bytes(v.Free)} of {Fmt.Bytes(v.Total)}" : "not connected";
        if (required is { } need)
        {
            text += $" · Required: {Fmt.Bytes(need)}";
            if (s is { } d && need > d.Free) text += " — not enough space";
        }
        return text;
    }

    private readonly ConcurrentDictionary<SyncAction, long> _copying = new();
    private readonly Queue<(double Seconds, long Bytes)> _speedSamples = new();
    private SyncPlan? _runPlan;
    private long _needLeft, _needRight, _doneLeft, _doneRight;

    private void StartSpaceTracking(SyncPlan plan)
    {
        _runPlan = plan;
        _needLeft = Needed(plan, Side.Left);
        _needRight = Needed(plan, Side.Right);
    }

    private void ResetCopyProgress()
    {
        foreach (var a in _copying.Keys) _runningJob?.FindRow(a.RelPath)?.ClearCopying();
        _copying.Clear();
        _speedSamples.Clear();
        _runPlan = null;
        _needLeft = _needRight = _doneLeft = _doneRight = 0;
    }

    private void CopyFinished(SyncAction a)
    {
        if (a.Kind != ActionKind.Copy) return;
        _copying.TryRemove(a, out _);
        if (a.Target == Side.Left) _doneLeft += a.Bytes; else _doneRight += a.Bytes;
    }

    /// <summary>Puts the percentage on the files being copied; returns the bytes of them done so far.</summary>
    private long ShowFileProgress()
    {
        long total = 0;
        foreach (var (a, done) in _copying)
        {
            total += Math.Min(done, a.Bytes);
            _runningJob?.FindRow(a.RelPath)?.SetCopying(a.Bytes > 0 ? Math.Min(100, done * 100.0 / a.Bytes) : 100);
        }
        return total;
    }

    private long CopyingTo(Side side)
    {
        long total = 0;
        foreach (var (a, done) in _copying)
            if (a.Target == side) total += Math.Min(done, a.Bytes);
        return total;
    }

    /// <summary>Speed over the last few seconds.</summary>
    private long CurrentSpeed(TimeSpan now, long bytes)
    {
        double s = now.TotalSeconds;
        _speedSamples.Enqueue((s, bytes));
        while (_speedSamples.Count > 2 && s - _speedSamples.Peek().Seconds > 4) _speedSamples.Dequeue();
        var (since, before) = _speedSamples.Peek();
        return s - since < 0.5 ? (long)(bytes / Math.Max(0.5, s)) : (long)(Math.Max(0, bytes - before) / (s - since));
    }
}
