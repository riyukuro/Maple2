using System;
using Maple2.Tools;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Maple2.Server.Tests;

// A test that compares a packet, a packet number or an error code with the Korean client's. It is left out while the
// tests run for the global client (CLIENT_VERSION=12); every other test has to pass there too. Whoever gives the global
// client its own form of the packet adds a test for it (Global/) and leaves this mark on the old one.
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class KmsClientOnlyAttribute : NUnitAttribute, IApplyToTest {
    public void ApplyToTest(Test test) {
        if (!ClientVersion.IsGms2 || test.RunState == RunState.NotRunnable) {
            return;
        }
        test.RunState = RunState.Ignored;
        test.Properties.Set(PropertyNames.SkipReason, "the Korean client's form");
    }
}
