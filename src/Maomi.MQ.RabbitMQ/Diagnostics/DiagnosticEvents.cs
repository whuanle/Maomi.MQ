// <copyright file="DiagnosticEvents.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

using System.Diagnostics;

namespace Maomi.MQ.Diagnostics;

/// <summary>Isolates optional DiagnosticListener callbacks from message delivery.</summary>
internal static class DiagnosticEvents
{
    /// <summary>Delivers an event without boxing payloads when no listener is active.</summary>
    /// <typeparam name="T">The event payload type.</typeparam>
    /// <param name="listener">The publisher or consumer listener.</param>
    /// <param name="name">The event name.</param>
    /// <param name="payload">The event payload.</param>
    internal static void Write<T>(DiagnosticListener listener, string name, in T payload)
    {
        if (!listener.IsEnabled())
        {
            return;
        }

        try
        {
            listener.Write(name, payload);
        }
        catch (Exception)
        {
            // Observers run synchronously. Propagating a callback exception after a successful
            // send can cause the caller to retry a message the broker already accepted.
        }
    }
}
