// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using _1RM.Model.Protocol.Base;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Platform;

namespace RdpSync.Tests;

[TestClass]
public sealed class LocalObservableObjectTests
{
    [TestMethod]
    public void ImplicitAndExplicitPropertyNamesAndSubscriberRemoval()
    {
        var model = new Sample();
        INotifyPropertyChanged observed = model;
        var notified = new List<string?>();
        PropertyChangedEventHandler listener = (sender, args) =>
        {
            Assert.AreSame(model, sender);
            notified.Add(args.PropertyName);
        };
        observed.PropertyChanged += listener;
        model.Name = null;
        model.Name = "alpha";
        model.Name = new string(new[] { 'a', 'l', 'p', 'h', 'a' });
        model.Name = null;
        model.SetAlias(4);
        model.RaisePropertyChanged(null);
        observed.PropertyChanged -= listener;
        model.Name = "not observed";
        CollectionAssert.AreEqual(new string?[] { nameof(Sample.Name), nameof(Sample.Name), "Alias", null }, notified);
    }

    [TestMethod]
    public void SuppressionDoesNotPreventAssignmentOrReplayOldNotifications()
    {
        var model = new Sample();
        var seen = new List<string?>();
        model.PropertyChanged += (_, args) => seen.Add(args.PropertyName);
        model.SetNotifyPropertyChangedEnabled(false);
        Assert.IsTrue(model.SetAlias(5));
        Assert.AreEqual(5, model.Counter);
        model.RaisePropertyChanged("Manual");
        model.SetNotifyPropertyChangedEnabled(true);
        Assert.AreEqual(0, seen.Count);
        Assert.IsFalse(model.SetAlias(5));
        Assert.IsTrue(model.SetAlias(6));
        CollectionAssert.AreEqual(new[] { "Alias" }, seen);
    }

    [TestMethod]
    public void CredentialCloneNeverNotifiesOriginalSubscriber()
    {
        var original = new Credential();
        int originalCalls = 0;
        int cloneCalls = 0;
        original.PropertyChanged += (_, _) => originalCalls++;
        var clone = original.CloneMe();
        clone.PropertyChanged += (_, _) => cloneCalls++;
        clone.Name = "clone";
        original.Name = "original";
        Assert.AreEqual(1, originalCalls);
        Assert.AreEqual(1, cloneCalls);
        Assert.AreEqual("clone", clone.Name);
        Assert.AreEqual("original", original.Name);
    }

    [TestMethod]
    public void MutingOneModelCannotSilenceItsMemberwiseClone()
    {
        var original = new Sample();
        original.SetNotifyPropertyChangedEnabled(false);
        var clone = original.Clone();
        int changes = 0;
        clone.PropertyChanged += (_, _) => changes++;
        clone.Name = "independent";
        Assert.AreEqual(1, changes);
    }

    [TestMethod]
    public void ReflectionBasedProfileUpdateCannotCopyNotificationState()
    {
        var fields = typeof(LocalObservableObject).GetFields(BindingFlags.Instance | BindingFlags.Public |
                                                              BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        Assert.AreEqual(0, fields.Length);
    }

    private sealed class Sample : LocalObservableObject
    {
        private string? _name;
        private int _counter;
        public string? Name { get => _name; set => SetAndNotifyIfChanged(ref _name, value); }
        internal int Counter => _counter;
        internal bool SetAlias(int value) => SetAndNotifyIfChanged(ref _counter, value, "Alias");
        internal Sample Clone() => (Sample)MemberwiseClone();
    }
}
