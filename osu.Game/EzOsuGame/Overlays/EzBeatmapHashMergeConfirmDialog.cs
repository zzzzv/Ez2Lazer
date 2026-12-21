// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Graphics.Sprites;
using osu.Game.EzOsuGame.Localization;
using osu.Game.Overlays.Dialog;

namespace osu.Game.EzOsuGame.Overlays
{
    /// <summary>
    /// Confirms merging duplicate-hash beatmaps and scores. The operation deletes duplicate beatmaps and empty sets,
    /// so it is presented as a dangerous action; a Realm backup is created before running.
    /// </summary>
    public partial class EzBeatmapHashMergeConfirmDialog : PopupDialog
    {
        public EzBeatmapHashMergeConfirmDialog(Action onConfirm)
        {
            ArgumentNullException.ThrowIfNull(onConfirm);

            Icon = FontAwesome.Solid.ExclamationTriangle;
            HeaderText = EzExperimentalSettings.MERGE_DUPLICATE_HASH_CONFIRM_HEADER;
            BodyText = EzExperimentalSettings.MERGE_DUPLICATE_HASH_CONFIRM_BODY;

            Buttons = new PopupDialogButton[]
            {
                new PopupDialogDangerousButton
                {
                    Text = EzExperimentalSettings.MERGE_DUPLICATE_HASH_CONFIRM_BUTTON,
                    Action = onConfirm,
                },
                new PopupDialogCancelButton
                {
                    Text = EzSettingsStrings.CANCEL_BUTTON,
                },
            };
        }
    }
}
