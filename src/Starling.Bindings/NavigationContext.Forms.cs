// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;

namespace Starling.Bindings;

internal sealed partial class NavigationContext
{
    private static readonly ConditionalWeakTable<Element, List<FormPlan>> FormPlans = [];
    private FormPlan? _plannedForm;
    private List<FormPlan>? _outgoingForms;

    internal void CancelFormPlans()
    {
        _plannedForm?.Cancel();
        while (_outgoingForms is { Count: > 0 } plans)
        {
            plans[^1].Cancel();
        }
    }

    // HTML §4.10.22.3. Keep a cancelable task for the form and for its chosen
    // navigable. Direct submit() calls can address independent frame targets.
    private void PlanFormNavigation(Element form, NavigationContext? destination, Action navigate)
    {
        var plans = FormPlans.GetOrCreateValue(form);
        var direct = form.FormStateIfAny?.Submission?.FromSubmitMethod == true;
        if (!direct || plans.Count != 0 && !plans[0].Direct)
        {
            while (plans.Count != 0)
            {
                plans[^1].Cancel();
            }
        }

        var top = WindowBinding.AssociatedDocument(WindowProxies.TopOf(Realm));
        var plan = new FormPlan(plans, this, top, destination, direct, navigate);
        if (destination is not null)
        {
            destination._plannedForm?.Cancel();
            destination._plannedForm = plan;
        }
        plans.Add(plan);
        (_outgoingForms ??= []).Add(plan);
        top.PlannedFormNavigations++;
        QueueTask(plan.Perform);
    }

    private sealed class FormPlan(List<FormPlan> plans, NavigationContext source, Document top,
        NavigationContext? destination, bool direct, Action navigate)
    {
        private Action? _navigate = navigate;

        public bool Direct { get; } = direct;

        public void Cancel()
        {
            _navigate = null;
            plans.Remove(this);
            source._outgoingForms!.Remove(this);
            top.PlannedFormNavigations--;
            if (destination is not null)
            {
                destination._plannedForm = null;
            }
        }

        public void Perform()
        {
            if (_navigate is not { } action)
            {
                return;
            }

            // A navigate listener can submit the same form again.
            Cancel();
            if (source.Navigation.IsFullyActive && (destination is null || destination.Navigation.IsFullyActive))
            {
                action();
            }
        }
    }
}
