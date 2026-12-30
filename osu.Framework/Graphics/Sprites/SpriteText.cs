// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Development;
using osu.Framework.Extensions.IEnumerableExtensions;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.IO.Stores;
using osu.Framework.Layout;
using osu.Framework.Localisation;
using osu.Framework.Screens;
using osu.Framework.Text;
using osu.Framework.Utils;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Graphics.Sprites
{
    /// <summary>
    /// A container for simple text rendering purposes. If more complex text rendering is required, use <see cref="TextFlowContainer"/> instead.
    /// </summary>
    public partial class SpriteText : Drawable, IHasLineBaseHeight, ITexturedShaderDrawable, IHasText, IHasFilterTerms, IFillFlowContainer, IHasCurrentValue<string>
    {
        /// <remarks>
        /// <c>U+00A0</c> is the Unicode NON-BREAKING SPACE character (distinct from the standard ASCII space).
        /// <c>U+202F</c> is the Unicode NARROW NO-BREAK SPACE character.
        /// </remarks>
        private static readonly char[] default_never_fixed_width_characters = { '.', ',', ':', ' ', '\u00A0', '\u202F' };

        [Resolved]
        private FontStore store { get; set; }

        [Resolved]
        private LocalisationManager localisation { get; set; }

        private ILocalisedBindableString localisedText;

        /// <summary>
        /// The shader which should be used for rendering this sprite text.
        /// </summary>
        /// <remarks>
        /// This is automatically populated, but may be overridden if required for special cases.
        /// If overriding, set in a <see cref="BackgroundDependencyLoaderAttribute"/> method or later.</remarks>
        public IShader TextureShader { get; protected set; }

        private IShader defaultTextureShader;

        private ShaderManager glyphArrayShaderManager;

        internal IShader GlyphArrayTextureShader { get; private set; }

        internal bool UsesDefaultTextureShader => ReferenceEquals(TextureShader, defaultTextureShader);

        // Font-store policy plus default shader; does not imply every glyph in the line uses the array (see UsesGlyphTextureArrayLayout).
        internal bool ShouldUseGlyphTextureArray => UsesDefaultTextureShader && store?.UsesGlyphTextureArray == true;

        private bool usesFontStoreGlyphTextureArray => ShouldUseGlyphTextureArray && !usesCustomGlyphLookupStore();

        // Entire laid-out line drew from GlyphAtlasRegion; draw node may batch into the R8 array shader path.
        internal bool UsesGlyphTextureArrayLayout { get; private set; }

        internal bool UsesGlyphTextureArrayLayoutForCurrentMode
            => charactersCache.IsValid && glyphTextureArrayModeInitialised && glyphTextureArrayRequestedMode && ShouldUseGlyphTextureArray && UsesGlyphTextureArrayLayout;

        private bool glyphTextureArrayRequestedMode;

        private bool glyphTextureArrayModeInitialised;

        public SpriteText()
        {
            current.BindValueChanged(text =>
            {
                // importantly, to avoid a feedback loop which will overwrite a localised text object, check equality of the resulting text before propagating a basic string to Text.
                // in the case localisedText is not yet setup, special consideration does not need to be given as it can be assumed the change to current was a user invoked change.
                if (localisedText == null || text.NewValue != localisedText.Value)
                    Text = text.NewValue;
            });

            AddLayout(charactersCache);
            AddLayout(shadowOffsetCache);
            AddLayout(textBuilderCache);
            AddLayout(customGlyphLookupStoreCache);
        }

        [BackgroundDependencyLoader]
        private void load(ShaderManager shaders)
        {
            localisedText = localisation.GetLocalisedBindableString(text);
            glyphArrayShaderManager = shaders;

            defaultTextureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
            TextureShader = defaultTextureShader;
            if (ShouldUseGlyphTextureArray)
                ensureGlyphArrayShader();

            // R8 can defer update-thread rasterisation; the legacy path prepares glyphs as upstream does.
            if (ShouldUseGlyphTextureArray && ThreadSafety.IsUpdateThread)
                return;

            foreach (var rune in localisedText.Value.EnumerateRunes())
            {
                _ = store.GetForSpriteText(font.FontName, rune.Value, ShouldUseGlyphTextureArray)
                    ?? store.GetForSpriteText(null, rune.Value, ShouldUseGlyphTextureArray);
            }
        }

        private int glyphsBuiltAtGeneration = -1;
        private int glyphLayoutGeneration;
        private GlyphRasterLod.Tracker lodTracker;
        private int committedRasterResolution;
        private int pendingRasterResolution;
        private int lookupRasterResolution;

        internal bool DisableRasterLod { get; set; }

        internal int CommittedRasterResolution => committedRasterResolution;

        internal int PendingRasterResolution => pendingRasterResolution;

        internal float RasterLodScale => lodTracker.Initialised ? lodTracker.CommittedScale : 1f;

        internal int RasterLodCommitCount => lodTracker.CommitCount;

        internal IReadOnlyList<TextBuilderGlyph> CharactersForLodTesting => characters;

        public override bool UpdateSubTree()
        {
            // Glyphs looked up before an outline face finishes loading are recorded as missing.
            // Rebuild once that face is ready, including while this text is still at alpha 0.
            if (store != null
                && glyphsBuiltAtGeneration >= 0
                && charactersCache.IsValid
                && store.LoadGeneration != glyphsBuiltAtGeneration)
            {
                invalidate(true, true);
            }

            if (charactersCache.IsValid && glyphTextureArrayModeInitialised && glyphTextureArrayRequestedMode != usesFontStoreGlyphTextureArray)
                invalidate(true, true);

            updateRasterLod();

            if (IsGlyphDrawReady && glyphTextureArrayModeInitialised && glyphTextureArrayRequestedMode && usesFontStoreGlyphTextureArray)
                FontStore.NoteGlyphDrawReady();

            if (!charactersCache.IsValid && store != null && !string.IsNullOrEmpty(displayedText))
                computeCharacters();

            bool uploadsReady = charactersCache.IsValid
                                && (!ShouldUseGlyphTextureArray || UsesGlyphTextureArrayLayoutForCurrentMode || areGlyphUploadsComplete());

            if (uploadsReady != IsGlyphDrawReady)
            {
                IsGlyphDrawReady = uploadsReady;
                Invalidate(Invalidation.DrawNode);
            }

            updatePresentationWait();

            if (ShouldUseGlyphTextureArray)
                ensureGlyphArrayShader();

            return base.UpdateSubTree();
        }

        protected override bool OnInvalidate(Invalidation invalidation, InvalidationSource source)
        {
            bool result = base.OnInvalidate(invalidation, source);

            // Parent layout can drop the character cache after this text has already
            // marked itself ready. Local invalidate() also drops that cache before
            // raising RequiredParentSizeToFit. Unrelated flags must leave readiness alone.
            if (charactersCache.IsValid || !IsGlyphDrawReady)
                return result;

            bool parentLayoutInvalidation = source == InvalidationSource.Parent
                                            && (invalidation & (Invalidation.DrawSize | Invalidation.Presence)) != 0;
            bool localLayoutInvalidation = source == InvalidationSource.Self;

            if (!parentLayoutInvalidation && !localLayoutInvalidation)
                return result;

            IsGlyphDrawReady = false;
            return true;
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            localisedText.BindValueChanged(str =>
            {
                current.Value = localisedText.Value;

                if (string.IsNullOrEmpty(str.NewValue))
                {
                    // We'll become not present and won't update the characters to set the size to 0, so do it manually
                    if (requiresAutoSizedWidth)
                        base.Width = Padding.TotalHorizontal;
                    if (requiresAutoSizedHeight)
                        base.Height = Padding.TotalVertical;
                }

                invalidate(true);
            }, true);
        }

        private LocalisableString text = string.Empty;

        /// <summary>
        /// Gets or sets the text to be displayed.
        /// </summary>
        public LocalisableString Text
        {
            get => text;
            set
            {
                if (text.Equals(value))
                    return;

                text = value;

                localisedText?.Text = value;
            }
        }

        private readonly BindableWithCurrent<string> current = new BindableWithCurrent<string>();

        public Bindable<string> Current
        {
            get => current.Current;
            set => current.Current = value;
        }

        private string displayedText => localisedText?.Value ?? text.ToString();

        private FontUsage font = FontUsage.Default;

        /// <summary>
        /// Contains information on the font used to display the text.
        /// </summary>
        public FontUsage Font
        {
            get => font;
            set
            {
                font = value;

                invalidate(true, true);
                shadowOffsetCache.Invalidate();
            }
        }

        private bool allowMultiline = true;

        /// <summary>
        /// True if the text should be wrapped if it gets too wide. Explicit line breaks are preserved when text shaping is available.
        /// </summary>
        /// <remarks>
        /// If enabled, <see cref="Truncate"/> will be disabled.
        /// </remarks>
        public bool AllowMultiline
        {
            get => allowMultiline;
            set
            {
                if (allowMultiline == value)
                    return;

                if (value)
                    Truncate = false;

                allowMultiline = value;
                invalidate(true, true);
            }
        }

        private bool shadow;

        /// <summary>
        /// True if a shadow should be displayed around the text.
        /// </summary>
        public bool Shadow
        {
            get => shadow;
            set
            {
                if (shadow == value)
                    return;

                shadow = value;

                Invalidate(Invalidation.DrawNode);
            }
        }

        private Color4 shadowColour = new Color4(0, 0, 0, 0.2f);

        /// <summary>
        /// The colour of the shadow displayed around the text. A shadow will only be displayed if the <see cref="Shadow"/> property is set to true.
        /// </summary>
        public Color4 ShadowColour
        {
            get => shadowColour;
            set
            {
                if (shadowColour == value)
                    return;

                shadowColour = value;

                Invalidate(Invalidation.DrawNode);
            }
        }

        private Vector2 shadowOffset = new Vector2(0, 0.06f);

        /// <summary>
        /// The offset of the shadow displayed around the text. A shadow will only be displayed if the <see cref="Shadow"/> property is set to true.
        /// </summary>
        public Vector2 ShadowOffset
        {
            get => shadowOffset;
            set
            {
                if (shadowOffset == value)
                    return;

                shadowOffset = value;

                invalidate(true);
                shadowOffsetCache.Invalidate();
            }
        }

        private bool useFullGlyphHeight = true;

        /// <summary>
        /// True if the <see cref="SpriteText"/>'s vertical size should be equal to <see cref="FontUsage.Size"/>  (the full height) or precisely the size of used characters.
        /// Set to false to allow better centering of individual characters/numerals/etc.
        /// </summary>
        public bool UseFullGlyphHeight
        {
            get => useFullGlyphHeight;
            set
            {
                if (useFullGlyphHeight == value)
                    return;

                useFullGlyphHeight = value;

                invalidate(true, true);
            }
        }

        private bool truncate;

        /// <summary>
        /// If true, text should be truncated when it exceeds the <see cref="Drawable.DrawWidth"/> of this <see cref="SpriteText"/>.
        /// </summary>
        /// <remarks>
        /// Has no effect if no <see cref="Width"/> or custom sizing is set.
        /// If enabled, <see cref="AllowMultiline"/> will be disabled.
        /// </remarks>
        public bool Truncate
        {
            get => truncate;
            set
            {
                if (truncate == value) return;

                if (value)
                    AllowMultiline = false;

                truncate = value;
                invalidate(true, true);
            }
        }

        private string ellipsisString = "…";

        /// <summary>
        /// When <see cref="Truncate"/> is enabled, this decides what string is used to signify that truncation has occured.
        /// Defaults to "…".
        /// </summary>
        public string EllipsisString
        {
            get => ellipsisString;
            set
            {
                if (ellipsisString == value) return;

                ellipsisString = value;
                invalidate(true, true);
            }
        }

        /// <summary>
        /// When <see cref="Truncate"/> is enabled, this indicates whether <see cref="Text"/> has been visually truncated.
        /// </summary>
        public bool IsTruncated { get; private set; }

        private float? committedLineBaseHeight;
        private bool committedLineBaseHeightIsMultiline;

        private bool requiresAutoSizedWidth => explicitWidth == null && (RelativeSizeAxes & Axes.X) == 0;

        private bool requiresAutoSizedHeight => explicitHeight == null && (RelativeSizeAxes & Axes.Y) == 0;

        private float? explicitWidth;

        /// <summary>
        /// Gets or sets the width of this <see cref="SpriteText"/>. The <see cref="SpriteText"/> will maintain this width when set.
        /// </summary>
        public override float Width
        {
            get
            {
                if (requiresAutoSizedWidth)
                    computeCharacters(forSize: true);
                return base.Width;
            }
            set
            {
                if (explicitWidth == value)
                    return;

                base.Width = value;
                explicitWidth = value;

                invalidate(true, true);
            }
        }

        private float maxWidth = float.PositiveInfinity;

        /// <summary>
        /// The maximum width of this <see cref="SpriteText"/>. Affects both auto and fixed sizing modes.
        /// </summary>
        /// <remarks>
        /// This becomes a relative value if this <see cref="SpriteText"/> is relatively-sized on the X-axis.
        /// </remarks>
        public float MaxWidth
        {
            get => maxWidth;
            set
            {
                if (maxWidth == value)
                    return;

                maxWidth = value;
                invalidate(true, true);
            }
        }

        private float? explicitHeight;

        /// <summary>
        /// Gets or sets the height of this <see cref="SpriteText"/>. The <see cref="SpriteText"/> will maintain this height when set.
        /// </summary>
        public override float Height
        {
            get
            {
                if (requiresAutoSizedHeight)
                    computeCharacters(forSize: true);
                return base.Height;
            }
            set
            {
                if (explicitHeight == value)
                    return;

                base.Height = value;
                explicitHeight = value;

                invalidate(true, true);
            }
        }

        /// <summary>
        /// Gets or sets the size of this <see cref="SpriteText"/>. The <see cref="SpriteText"/> will maintain this size when set.
        /// </summary>
        public override Vector2 Size
        {
            get
            {
                if (requiresAutoSizedWidth || requiresAutoSizedHeight)
                    computeCharacters(forSize: true);
                return base.Size;
            }
            set
            {
                Width = value.X;
                Height = value.Y;
            }
        }

        private Vector2 spacing;

        /// <summary>
        /// Gets or sets the spacing between characters of this <see cref="SpriteText"/>.
        /// </summary>
        public Vector2 Spacing
        {
            get => spacing;
            set
            {
                if (spacing == value)
                    return;

                spacing = value;

                invalidate(true, true);
            }
        }

        private MarginPadding padding;

        /// <summary>
        /// Shrinks the space which may be occupied by characters of this <see cref="SpriteText"/> by the specified amount on each side.
        /// </summary>
        public MarginPadding Padding
        {
            get => padding;
            set
            {
                if (padding.Equals(value))
                    return;

                if (!Validation.IsFinite(value)) throw new ArgumentException($@"{nameof(Padding)} must be finite, but is {value}.");

                padding = value;

                invalidate(true, true);
            }
        }

        public override bool IsPresent => base.IsPresent && (AlwaysPresent || !string.IsNullOrEmpty(displayedText));

        #region Characters

        private readonly LayoutValue charactersCache = new LayoutValue(Invalidation.DrawSize | Invalidation.Presence, InvalidationSource.Parent);

        private readonly List<TextBuilderGlyph> retainedCharacters = new List<TextBuilderGlyph>();

        private GlyphPreparation.Group glyphPreparationGroup;
        private ShapedText preparedShapedText;
        private bool preparedShapedTextLayoutReady;

        private bool holdingScreenPresentation;

        private Screen presentationScreen;

        /// <summary>
        /// True after the current line has been laid out and its textures have been uploaded.
        /// </summary>
        internal bool IsGlyphDrawReady { get; private set; }

        /// <summary>
        /// Glyph list to be passed to <see cref="TextBuilder"/>.
        /// </summary>
        private readonly List<TextBuilderGlyph> charactersBacking = new List<TextBuilderGlyph>();

        /// <summary>
        /// The characters in local space.
        /// </summary>
        private List<TextBuilderGlyph> characters
        {
            get
            {
                computeCharacters();
                return charactersBacking;
            }
        }

        internal bool HasValidCharacterLayout => charactersCache.IsValid;

        /// <summary>
        /// Glyphs for the draw snapshot. An invalidated layout keeps the last committed line
        /// instead of running another layout that can miss the frame budget.
        /// </summary>
        internal List<TextBuilderGlyph> CharactersForDraw
        {
            get
            {
                if (!charactersCache.IsValid)
                    return charactersBacking;

                return characters;
            }
        }

        /// <summary>
        /// Compute character textures and positions.
        /// </summary>
        private void computeCharacters(bool forSize = false)
        {
            if (LoadState >= LoadState.Loaded)
                ThreadSafety.EnsureUpdateThread();

            if (store == null)
                return;

            // Custom bitmap stores ignore FontStore lookups. R8 preparation keyed by Font.FontName
            // would otherwise defer the first layout and leave auto-size at 0.
            bool useGlyphTextureArray = usesFontStoreGlyphTextureArray;

            if (useGlyphTextureArray)
                ensureGlyphArrayShader();

            if (charactersCache.IsValid && glyphTextureArrayModeInitialised && glyphTextureArrayRequestedMode != useGlyphTextureArray)
                invalidate(true, true);

            if (charactersCache.IsValid)
                return;

            lookupRasterResolution = committedRasterResolution;
            int layoutGeneration = store.LoadGeneration;
            glyphLayoutGeneration = layoutGeneration;

            if (useGlyphTextureArray)
            {
                _ = getTextBuilder(true);
                glyphArrayLookupStore?.BeginLayout(layoutGeneration);
                rgbaFallbackLookupStore?.BeginLayout(layoutGeneration);
            }

            if (useGlyphTextureArray && !string.IsNullOrEmpty(displayedText) && !ensureGlyphsPrepared(useGlyphTextureArray))
            {
                updatePresentationWait();

                // Keep the previous committed size until replacement glyph metrics are available.
                if (forSize && requiresAutoSizedWidth)
                {
                    base.Width = charactersBacking.Count == 0 ? Math.Min(Padding.TotalHorizontal + Font.Size * displayedText.Length, MaxWidth) : Math.Min(base.Width, MaxWidth);
                }

                return;
            }

            if (store.LoadGeneration != layoutGeneration)
            {
                updatePresentationWait();
                return;
            }

            if (useGlyphTextureArray && !store.AreShapedGlyphCachesReady)
            {
                updatePresentationWait();
                return;
            }

            bool shortSizeRead = forSize && displayedText != null && displayedText.Length <= 8;

            if (useGlyphTextureArray && !shortSizeRead && FontStore.IsLayoutBudgetSpent)
            {
                updatePresentationWait();
                return;
            }

            long layoutStart = Stopwatch.GetTimestamp();

            glyphTextureArrayRequestedMode = useGlyphTextureArray;
            glyphTextureArrayModeInitialised = true;

            // Previous characters stay in place until this line is ready to commit.
            retainedCharacters.Clear();
            if (charactersBacking.Count > 0)
                retainedCharacters.AddRange(charactersBacking);

            charactersBacking.Clear();

            // Todo: Re-enable this assert after autosize is split into two passes.
            // Debug.Assert(!isComputingCharacters, "Cyclic invocation of computeCharacters()!");

            Vector2 textBounds = Vector2.Zero;
            float layoutLineBaseHeight = font.Size;
            bool layoutLineBaseHeightIsMultiline = false;
            bool layoutUsesGlyphArray = false;
            bool layoutIsTruncated = false;
            bool committed = false;

            try
            {
                if (string.IsNullOrEmpty(displayedText))
                {
                    layoutIsTruncated = false;
                }
                else
                {
                    TextBuilder textBuilder = getTextBuilder(useGlyphTextureArray);

                    textBuilder.Reset();
                    textBuilder.AddText(displayedText, preparedShapedText);

                    if (useGlyphTextureArray && glyphArrayLookupStore?.LayoutWasDeferred == true)
                    {
                        committed = false;
                    }
                    else
                    {
                        bool useGlyphArrayLayout = useGlyphTextureArray && allCharactersUseGlyphArray();

                        if (useGlyphTextureArray && !useGlyphArrayLayout)
                        {
                            if (!ensureRgbaFallbackGlyphsPrepared(textBuilder))
                            {
                                glyphArrayLookupStore?.DeferLayout();
                            }
                            else
                            {
                                textBuilder = getTextBuilder(false, useGlyphArrayFallback: true);
                                rgbaFallbackLookupStore?.BeginLayout(layoutGeneration);
                                textBuilder.Reset();
                                textBuilder.AddText(displayedText, preparedShapedText);
                            }
                        }

                        layoutUsesGlyphArray = useGlyphArrayLayout;
                        textBounds = textBuilder.Bounds;
                        layoutLineBaseHeightIsMultiline = !textBuilder.TryGetLineBaseHeight(out layoutLineBaseHeight);
                        layoutIsTruncated = textBuilder is TruncatingTextBuilder truncatingTextBuilder && truncatingTextBuilder.IsTruncated;
                    }
                }

                committed |= store.LoadGeneration == layoutGeneration
                             && (!useGlyphTextureArray || store.AreShapedGlyphCachesReady)
                             && (!useGlyphTextureArray || glyphArrayLookupStore?.LayoutWasDeferred != true)
                             && (!useGlyphTextureArray || rgbaFallbackLookupStore?.LayoutWasDeferred != true);
            }
            finally
            {
                if (!committed)
                {
                    charactersBacking.Clear();
                    charactersBacking.AddRange(retainedCharacters);
                }
            }

            if (!committed)
            {
                updatePresentationWait();
                return;
            }

            UsesGlyphTextureArrayLayout = layoutUsesGlyphArray;
            IsTruncated = layoutIsTruncated;
            committedLineBaseHeight = layoutLineBaseHeight;
            committedLineBaseHeightIsMultiline = layoutLineBaseHeightIsMultiline;

            if (requiresAutoSizedWidth)
                base.Width = textBounds.X + Padding.Right;
            if (requiresAutoSizedHeight)
                base.Height = textBounds.Y + Padding.Bottom;

            base.Width = Math.Min(base.Width, MaxWidth);

            charactersCache.Validate();
            IsGlyphDrawReady = !useGlyphTextureArray || UsesGlyphTextureArrayLayout || areGlyphUploadsComplete();
            glyphsBuiltAtGeneration = layoutGeneration;
            if (useGlyphTextureArray)
                FontStore.ChargeLayout(Stopwatch.GetTimestamp() - layoutStart);
            updatePresentationWait();

            // Size may be unchanged, but every buffered draw node still has to pick up this commit.
            Invalidate(Invalidation.DrawNode);
        }

        private bool ensureGlyphsPrepared(bool useGlyphTextureArray)
        {
            if (!useGlyphTextureArray)
                return true;

            if (!store.AreShapedGlyphCachesReady)
                return false;

            if (glyphPreparationGroup is { IsComplete: false })
                return false;

            bool preparationGroupCompleted = glyphPreparationGroup != null;
            glyphPreparationGroup = null;

            TextBuilder textBuilder = getTextBuilder(useGlyphTextureArray);

            if (preparationGroupCompleted && preparedShapedText != null && preparedShapedTextLayoutReady)
            {
                if (!areShapedGlyphCachesReady(preparedShapedText))
                    return false;

                if (areShapedGlyphsPrepared(preparedShapedText, useGlyphTextureArray))
                {
                    if (hasShapedGlyphPreparationFailure(preparedShapedText, useGlyphTextureArray))
                        return ensureCodepointFallbackGlyphsPrepared(useGlyphTextureArray, textBuilder);

                    return true;
                }
            }

            if (!font.FixedWidth && ((IShapedTextGlyphLookupStore)store).TryShapeText(font.FontName, displayedText, out preparedShapedText))
            {
                preparedShapedTextLayoutReady = false;
                ShapedText sourceShapedText = preparedShapedText;

                if (!ensureShapedLayoutGlyphsPrepared(sourceShapedText, textBuilder, useGlyphTextureArray, out bool textExceedsWidth))
                    return false;

                preparedShapedText = textBuilder.PrepareShapedTextForLayout(preparedShapedText);
                preparedShapedTextLayoutReady = true;

                if (!areShapedGlyphCachesReady(preparedShapedText))
                    return false;

                var shapedGroup = new GlyphPreparation.Group();
                bool hasMissingGlyphs = false;
                bool hasShapedFailures = false;

                foreach (ShapedTextGlyph glyph in preparedShapedText.Glyphs)
                {
                    if (glyph.Source == null)
                    {
                        enqueueShapedCodepointGlyph(glyph.Codepoint, useGlyphTextureArray, shapedGroup, ref hasMissingGlyphs);
                        continue;
                    }

                    if (isShapedGlyphCached(glyph, useGlyphTextureArray, lookupRasterResolution))
                    {
                        hasShapedFailures |= glyph.Owner.HasShapedGlyphPreparationFailed(glyph.Source, glyph.GlyphIndex, useGlyphTextureArray);
                        continue;
                    }

                    GlyphPreparation.Enqueue(glyph.Owner, glyph.Source, glyph.GlyphIndex, glyph.Codepoint, useGlyphTextureArray, shapedGroup, lookupRasterResolution);
                    hasMissingGlyphs = true;
                }

                if (preparedShapedText.ContainsUnshapedGlyphs)
                    enqueueFallbackCharacterGlyph(useGlyphTextureArray, textBuilder, shapedGroup, ref hasMissingGlyphs);

                if (hasShapedFailures)
                {
                    enqueueCodepointFallbackGlyphs(useGlyphTextureArray, textBuilder, shapedGroup, ref hasMissingGlyphs);
                    enqueueFailedShapedGlyphsForRgba(preparedShapedText, shapedGroup, ref hasMissingGlyphs);
                }

                if ((textExceedsWidth || hasShapedFailures)
                    && !preparedShapedText.IsTruncated
                    && textBuilder is TruncatingTextBuilder truncatingBuilder)
                    prepareEllipsisGlyphs(truncatingBuilder.EllipsisString, truncatingBuilder.FallbackCharacter, useGlyphTextureArray, shapedGroup, ref hasMissingGlyphs);

                if (!hasMissingGlyphs)
                    return true;

                glyphPreparationGroup = shapedGroup;
                if (!shapedGroup.IsComplete)
                    return false;

                if (!areShapedGlyphsPrepared(preparedShapedText, useGlyphTextureArray))
                    return false;

                if (hasShapedGlyphPreparationFailure(preparedShapedText, useGlyphTextureArray))
                    return ensureCodepointFallbackGlyphsPrepared(useGlyphTextureArray, textBuilder);

                glyphPreparationGroup = null;
                return true;
            }

            preparedShapedText = null;
            preparedShapedTextLayoutReady = false;

            string[] fontNames = new string[3];
            int fontNameCount = copyFontNames(fontNames);
            var missing = new List<(string fontName, int codepoint)>();
            collectLayoutGlyphs(textBuilder, useGlyphTextureArray, fontNames, fontNameCount, missing);

            if (missing.Count == 0)
                return true;

            // R8 misses are prepared off the update thread to avoid unbounded first-fill rasterisation.
            var group = new GlyphPreparation.Group();

            for (int i = 0; i < missing.Count; i++)
                GlyphPreparation.Enqueue(store, missing[i].fontName, missing[i].codepoint, useGlyphTextureArray, group, lookupRasterResolution);

            glyphPreparationGroup = group;
            return group.IsComplete;
        }

        private bool ensureShapedLayoutGlyphsPrepared(
            ShapedText shapedText,
            TextBuilder textBuilder,
            bool useGlyphTextureArray,
            out bool textExceedsWidth)
        {
            if (shapedText.ContainsUnshapedGlyphs)
            {
                var fallbackGroup = new GlyphPreparation.Group();
                bool hasMissingFallbackGlyphs = false;

                foreach (ShapedTextGlyph glyph in shapedText.Glyphs)
                {
                    if (glyph.Source == null)
                        enqueueShapedCodepointGlyph(glyph.Codepoint, useGlyphTextureArray, fallbackGroup, ref hasMissingFallbackGlyphs);
                }

                enqueueFallbackCharacterGlyph(useGlyphTextureArray, textBuilder, fallbackGroup, ref hasMissingFallbackGlyphs);

                if (hasMissingFallbackGlyphs && !fallbackGroup.IsComplete)
                {
                    glyphPreparationGroup = fallbackGroup;
                    textExceedsWidth = false;
                    return false;
                }
            }

            textExceedsWidth = textBuilder is TruncatingTextBuilder
                               && textBuilder.MeasureShapedTextWidth(shapedText) > textBuilder.ShapedTextMaxWidth;

            if (textExceedsWidth && textBuilder is TruncatingTextBuilder truncatingTextBuilder)
            {
                var ellipsisGroup = new GlyphPreparation.Group();
                bool hasMissingEllipsisGlyphs = false;
                prepareEllipsisGlyphs(
                    truncatingTextBuilder.EllipsisString,
                    truncatingTextBuilder.FallbackCharacter,
                    useGlyphTextureArray,
                    ellipsisGroup,
                    ref hasMissingEllipsisGlyphs);

                if (hasMissingEllipsisGlyphs && !ellipsisGroup.IsComplete)
                {
                    glyphPreparationGroup = ellipsisGroup;
                    return false;
                }
            }

            return true;
        }

        private bool areShapedGlyphsPrepared(ShapedText shapedText, bool useGlyphTextureArray)
        {
            foreach (ShapedTextGlyph glyph in shapedText.Glyphs)
            {
                if (glyph.Source == null)
                {
                    if (!isCodepointGlyphPrepared(glyph.Codepoint, useGlyphTextureArray))
                        return false;

                    continue;
                }

                if (!isShapedGlyphCached(glyph, useGlyphTextureArray, lookupRasterResolution))
                    return false;
            }

            return true;
        }

        private static bool areShapedGlyphCachesReady(ShapedText shapedText)
        {
            foreach (ShapedTextGlyph glyph in shapedText.Glyphs)
            {
                if (!glyph.Owner.AreShapedGlyphCachesReady)
                    return false;
            }

            return true;
        }

        private bool hasShapedGlyphPreparationFailure(ShapedText shapedText, bool useGlyphTextureArray)
        {
            foreach (ShapedTextGlyph glyph in shapedText.Glyphs)
            {
                if (glyph.Source == null)
                    continue;

                if (glyph.Owner.HasShapedGlyphPreparationFailed(glyph.Source, glyph.GlyphIndex, useGlyphTextureArray))
                    return true;
            }

            return false;
        }

        private bool ensureCodepointFallbackGlyphsPrepared(bool useGlyphTextureArray, TextBuilder textBuilder)
        {
            var group = new GlyphPreparation.Group();
            bool hasMissingGlyphs = false;
            enqueueCodepointFallbackGlyphs(useGlyphTextureArray, textBuilder, group, ref hasMissingGlyphs);
            enqueueFailedShapedGlyphsForRgba(preparedShapedText, group, ref hasMissingGlyphs);

            if (!hasMissingGlyphs)
                return true;

            glyphPreparationGroup = group;
            return group.IsComplete;
        }

        private bool ensureRgbaFallbackGlyphsPrepared(TextBuilder textBuilder)
        {
            var group = new GlyphPreparation.Group();
            bool hasMissingGlyphs = false;

            if (preparedShapedText != null)
            {
                IShapedTextGlyphLookupStore shapedStore = store;

                foreach (ShapedTextGlyph glyph in preparedShapedText.Glyphs)
                {
                    if (glyph.Source == null)
                    {
                        enqueueShapedCodepointGlyph(glyph.Codepoint, useGlyphTextureArray: false, group, ref hasMissingGlyphs);
                        continue;
                    }

                    if (shapedStore.TryGetCachedShapedGlyph(glyph, useGlyphTextureArray: false))
                        continue;

                    GlyphPreparation.Enqueue(glyph.Owner, glyph.Source, glyph.GlyphIndex, glyph.Codepoint, useArray: false, group, 0);
                    hasMissingGlyphs = true;
                }

                if (preparedShapedText.ContainsUnshapedGlyphs)
                    enqueueFallbackCharacterGlyph(useGlyphTextureArray: false, textBuilder, group, ref hasMissingGlyphs);

                if (hasShapedGlyphPreparationFailure(preparedShapedText, useGlyphTextureArray: false))
                    enqueueCodepointFallbackGlyphs(useGlyphTextureArray: false, textBuilder, group, ref hasMissingGlyphs);
            }
            else
            {
                enqueueCodepointFallbackGlyphs(useGlyphTextureArray: false, textBuilder, group, ref hasMissingGlyphs);
            }

            if (textBuilder is TruncatingTextBuilder truncatingTextBuilder
                && (truncatingTextBuilder.IsTruncated || preparedShapedText?.ContainsUnshapedGlyphs == true))
                prepareEllipsisGlyphs(truncatingTextBuilder.EllipsisString, truncatingTextBuilder.FallbackCharacter, useGlyphTextureArray: false, group, ref hasMissingGlyphs);

            if (!hasMissingGlyphs)
                return true;

            glyphPreparationGroup = group;
            return group.IsComplete;
        }

        private void enqueueFailedShapedGlyphsForRgba(ShapedText shapedText, GlyphPreparation.Group group, ref bool hasMissingGlyphs)
        {
            if (shapedText == null)
                return;

            IShapedTextGlyphLookupStore shapedStore = store;

            foreach (ShapedTextGlyph glyph in shapedText.Glyphs)
            {
                if (glyph.Source == null)
                    continue;

                if (!glyph.Owner.HasShapedGlyphPreparationFailed(glyph.Source, glyph.GlyphIndex, useGlyphTextureArray: true)
                    || shapedStore.TryGetCachedShapedGlyph(glyph, useGlyphTextureArray: false))
                    continue;

                GlyphPreparation.Enqueue(glyph.Owner, glyph.Source, glyph.GlyphIndex, glyph.Codepoint, useArray: false, group: group, rasterResolution: 0);
                hasMissingGlyphs = true;
            }
        }

        private void enqueueCodepointFallbackGlyphs(
            bool useGlyphTextureArray,
            TextBuilder textBuilder,
            GlyphPreparation.Group group,
            ref bool hasMissingGlyphs)
        {
            string[] fontNames = new string[3];
            int fontNameCount = copyFontNames(fontNames);
            var missing = new List<(string fontName, int codepoint)>();
            collectLayoutGlyphs(textBuilder, useGlyphTextureArray, fontNames, fontNameCount, missing);

            foreach ((string fontName, int codepoint) in missing)
            {
                GlyphPreparation.Enqueue(store, fontName, codepoint, useGlyphTextureArray, group, lookupRasterResolution);
                hasMissingGlyphs = true;
            }
        }

        private void collectLayoutGlyphs(
            TextBuilder textBuilder,
            bool useGlyphTextureArray,
            string[] fontNames,
            int fontNameCount,
            List<(string fontName, int codepoint)> missing)
        {
            collectMissingGlyphs(displayedText, useGlyphTextureArray, fontNames, fontNameCount, missing);
            collectMissingGlyph(textBuilder.FallbackCharacter, useGlyphTextureArray, fontNames, fontNameCount, missing);

            // Cache-only R8 layout looks up this glyph for FixedWidth advances even when the text itself does not contain it.
            if (font.FixedWidth)
                collectMissingGlyph(FixedWidthReferenceCharacter, useGlyphTextureArray, fontNames, fontNameCount, missing);

            if (textBuilder is TruncatingTextBuilder truncatingTextBuilder)
                collectMissingGlyphs(truncatingTextBuilder.EllipsisString, useGlyphTextureArray, fontNames, fontNameCount, missing);
        }

        private void collectMissingGlyphs(
            string text,
            bool useGlyphTextureArray,
            string[] fontNames,
            int fontNameCount,
            List<(string fontName, int codepoint)> missing)
        {
            if (string.IsNullOrEmpty(text))
                return;

            foreach (var rune in text.EnumerateRunes())
                collectMissingGlyph(rune.Value, useGlyphTextureArray, fontNames, fontNameCount, missing);
        }

        private void collectMissingGlyph(
            int codepoint,
            bool useGlyphTextureArray,
            string[] fontNames,
            int fontNameCount,
            List<(string fontName, int codepoint)> missing)
        {
            if (tryGetMissingFontName(codepoint, useGlyphTextureArray, fontNames, fontNameCount, out string fontName)
                && !containsMissing(missing, fontName, codepoint))
                missing.Add((fontName, codepoint));
        }

        private void prepareEllipsisGlyphs(
            string ellipsis,
            char fallbackCharacter,
            bool useGlyphTextureArray,
            GlyphPreparation.Group group,
            ref bool hasMissingGlyphs)
        {
            if (string.IsNullOrEmpty(ellipsis) || font.FixedWidth)
                return;

            if (((IShapedTextGlyphLookupStore)store).TryShapeText(font.FontName, ellipsis, out ShapedText shapedEllipsis))
            {
                foreach (ShapedTextGlyph glyph in shapedEllipsis.Glyphs)
                {
                    if (glyph.Source == null)
                    {
                        enqueueShapedCodepointGlyph(glyph.Codepoint, useGlyphTextureArray, group, ref hasMissingGlyphs);
                        continue;
                    }

                    if (isShapedGlyphCached(glyph, useGlyphTextureArray, lookupRasterResolution))
                        continue;

                    GlyphPreparation.Enqueue(glyph.Owner, glyph.Source, glyph.GlyphIndex, glyph.Codepoint, useGlyphTextureArray, group, lookupRasterResolution);
                    hasMissingGlyphs = true;
                }
            }

            string[] fontNames = new string[3];
            int fontNameCount = copyFontNames(fontNames);
            var missing = new List<(string fontName, int codepoint)>();
            collectMissingGlyphs(ellipsis, useGlyphTextureArray, fontNames, fontNameCount, missing);
            collectMissingGlyph(fallbackCharacter, useGlyphTextureArray, fontNames, fontNameCount, missing);

            foreach ((string fontName, int codepoint) in missing)
            {
                GlyphPreparation.Enqueue(store, fontName, codepoint, useGlyphTextureArray, group, lookupRasterResolution);
                hasMissingGlyphs = true;
            }
        }

        private static bool containsMissing(List<(string fontName, int codepoint)> missing, string fontName, int codepoint)
        {
            for (int i = 0; i < missing.Count; i++)
            {
                if (missing[i].codepoint == codepoint && missing[i].fontName == fontName)
                    return true;
            }

            return false;
        }

        private bool tryGetMissingFontName(int codepoint, bool useGlyphTextureArray, string[] fontNames, int fontNameCount, out string fontName)
        {
            for (int i = 0; i < fontNameCount; i++)
            {
                CodepointCacheState state = getCodepointCacheState(fontNames[i], codepoint, useGlyphTextureArray);

                if (state == CodepointCacheState.HasGlyph)
                {
                    fontName = null;
                    return false;
                }

                if (state == CodepointCacheState.Missing)
                {
                    fontName = fontNames[i];
                    return true;
                }
            }

            fontName = null;
            return false;
        }

        private bool tryGetMissingFontName(int codepoint, bool useGlyphTextureArray, out string fontName)
        {
            string primaryName = font.FontName;
            CodepointCacheState primaryState = getCodepointCacheState(primaryName, codepoint, useGlyphTextureArray);

            if (primaryState == CodepointCacheState.HasGlyph)
            {
                fontName = null;
                return false;
            }

            if (primaryState == CodepointCacheState.Missing)
            {
                fontName = primaryName;
                return true;
            }

            string familyName = font.FontNameNoFamily;

            if (familyName != primaryName)
            {
                CodepointCacheState familyState = getCodepointCacheState(familyName, codepoint, useGlyphTextureArray);

                if (familyState == CodepointCacheState.HasGlyph)
                {
                    fontName = null;
                    return false;
                }

                if (familyState == CodepointCacheState.Missing)
                {
                    fontName = familyName;
                    return true;
                }
            }

            if (primaryName.Length > 0 && familyName.Length > 0)
            {
                CodepointCacheState emptyNameState = getCodepointCacheState(string.Empty, codepoint, useGlyphTextureArray);

                if (emptyNameState == CodepointCacheState.HasGlyph)
                {
                    fontName = null;
                    return false;
                }

                if (emptyNameState == CodepointCacheState.Missing)
                {
                    fontName = string.Empty;
                    return true;
                }
            }

            fontName = null;
            return false;
        }

        private CodepointCacheState getCodepointCacheState(string fontName, int codepoint, bool useGlyphTextureArray)
        {
            bool hasCachedGlyph = store.TryGetCachedSpriteTextGlyph(fontName, codepoint, useGlyphTextureArray, lookupRasterResolution, out ITexturedCharacterGlyph glyph, out _);

            if (!hasCachedGlyph)
                return CodepointCacheState.Missing;

            if (glyph != null)
                return CodepointCacheState.HasGlyph;

            return GlyphPreparation.HasCodepointFailure(store, fontName, codepoint, useGlyphTextureArray)
                ? CodepointCacheState.Failed
                : CodepointCacheState.CachedMiss;
        }

        private bool isCodepointGlyphPrepared(int codepoint, bool useGlyphTextureArray)
            => !tryGetMissingFontName(codepoint, useGlyphTextureArray, out _);

        private bool isShapedGlyphCached(ShapedTextGlyph glyph, bool useGlyphTextureArray, int rasterResolution)
        {
            if (glyph.Source == null)
                return isCodepointGlyphPrepared(glyph.Codepoint, useGlyphTextureArray);

            if (rasterResolution > 0)
                return glyph.Owner.GetCachedShapedGlyph(glyph, useGlyphTextureArray, rasterResolution) != null;

            return ((IShapedTextGlyphLookupStore)store).TryGetCachedShapedGlyph(glyph, useGlyphTextureArray);
        }

        private float computeScreenScale()
        {
            if (LoadState < LoadState.Ready)
                return 1f;

            Vector2 scale = DrawInfo.Matrix.ExtractScale().Xy;
            float screenScale = Math.Max(Math.Abs(scale.X), Math.Abs(scale.Y));
            return float.IsFinite(screenScale) && screenScale > 0 ? screenScale : 1f;
        }

        private void updateRasterLod()
        {
            if (DisableRasterLod || store == null || !usesFontStoreGlyphTextureArray)
                return;

            if (lodTracker.Update(computeScreenScale()))
            {
                int nextResolution = GlyphRasterLod.IsBaseLod(lodTracker.CommittedScale)
                    ? 0
                    : store.NormalizeRasterResolution(GlyphRasterLod.GetRasterResolution(store.ScaleAdjust, lodTracker.CommittedScale));

                // A scale that settles back onto the committed bucket must clear a higher tier that was only pending.
                pendingRasterResolution = nextResolution;
            }

            if (pendingRasterResolution == committedRasterResolution)
                return;

            if (!charactersCache.IsValid || string.IsNullOrEmpty(displayedText))
            {
                committedRasterResolution = pendingRasterResolution;
                return;
            }

            int previousLookup = lookupRasterResolution;
            lookupRasterResolution = pendingRasterResolution;

            try
            {
                if (!ensureGlyphsPrepared(ShouldUseGlyphTextureArray))
                    return;

                committedRasterResolution = pendingRasterResolution;
                invalidate(true, true);
            }
            finally
            {
                lookupRasterResolution = previousLookup;
            }
        }

        private void enqueueShapedCodepointGlyph(
            int codepoint,
            bool useGlyphTextureArray,
            GlyphPreparation.Group group,
            ref bool hasMissingGlyphs)
        {
            if (!tryGetMissingFontName(codepoint, useGlyphTextureArray, out string fontName))
                return;

            GlyphPreparation.Enqueue(store, fontName, codepoint, useGlyphTextureArray, group, lookupRasterResolution);
            hasMissingGlyphs = true;
        }

        private void enqueueFallbackCharacterGlyph(
            bool useGlyphTextureArray,
            TextBuilder textBuilder,
            GlyphPreparation.Group group,
            ref bool hasMissingGlyphs)
        {
            if (!tryGetMissingFontName(textBuilder.FallbackCharacter, useGlyphTextureArray, out string fontName))
                return;

            GlyphPreparation.Enqueue(store, fontName, textBuilder.FallbackCharacter, useGlyphTextureArray, group, lookupRasterResolution);
            hasMissingGlyphs = true;
        }

        private enum CodepointCacheState
        {
            CachedMiss,
            Failed,
            HasGlyph,
            Missing,
        }

        private int copyFontNames(string[] fontNames)
        {
            int count = 0;
            add(font.FontName);
            add(font.FontNameNoFamily);
            add(string.Empty);
            return count;

            void add(string name)
            {
                name ??= string.Empty;

                for (int i = 0; i < count; i++)
                {
                    if (fontNames[i] == name)
                        return;
                }

                fontNames[count++] = name;
            }
        }

        private bool areGlyphUploadsComplete()
        {
            for (int i = 0; i < charactersBacking.Count; i++)
            {
                Texture texture = charactersBacking[i].Texture;

                if (texture is GlyphAtlasRegion region)
                {
                    if (!region.IsResident)
                        return false;

                    continue;
                }

                if (!texture.UploadComplete)
                    return false;
            }

            return true;
        }

        private Screen findOwningScreen()
        {
            for (Drawable cursor = this; cursor != null; cursor = cursor.Parent)
            {
                if (cursor is Screen screen)
                    return screen;
            }

            return null;
        }

        private void updatePresentationWait()
        {
            Screen screen = findOwningScreen();
            bool wait = ShouldUseGlyphTextureArray
                        && screen != null
                        && screen.IsAwaitingFirstPresentation
                        && !string.IsNullOrEmpty(displayedText)
                        && !IsGlyphDrawReady;

            if (wait && holdingScreenPresentation && presentationScreen == screen)
                return;

            if (holdingScreenPresentation && presentationScreen != null)
                presentationScreen.ReleaseGlyphPresentation();

            holdingScreenPresentation = false;
            presentationScreen = screen;

            if (!wait)
                return;

            screen.RetainGlyphPresentation();
            holdingScreenPresentation = true;
        }

        private bool allCharactersUseGlyphArray()
        {
            foreach (TextBuilderGlyph character in charactersBacking)
            {
                if (character.Texture is not GlyphAtlasRegion)
                    return false;
            }

            return true;
        }

        private void ensureGlyphArrayShader()
        {
            if (GlyphArrayTextureShader == null && glyphArrayShaderManager != null)
                GlyphArrayTextureShader = glyphArrayShaderManager.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
        }

        private readonly LayoutValue<Vector2> shadowOffsetCache = new LayoutValue<Vector2>(Invalidation.DrawInfo, InvalidationSource.Parent);

        private Vector2 premultipliedShadowOffset =>
            shadowOffsetCache.IsValid ? shadowOffsetCache.Value : shadowOffsetCache.Value = ToScreenSpace(shadowOffset * Font.Size) - ToScreenSpace(Vector2.Zero);

        #endregion

        #region Invalidation

        private void invalidate(bool characters = false, bool textBuilder = false)
        {
            if (characters)
            {
                charactersCache.Invalidate();
                glyphPreparationGroup = null;
                preparedShapedText = null;
                preparedShapedTextLayoutReady = false;
            }

            if (textBuilder)
                InvalidateTextBuilder();

            Invalidate(Invalidation.RequiredParentSizeToFit);
        }

        #endregion

        #region DrawNode

        protected override DrawNode CreateDrawNode() => new SpriteTextDrawNode(this);

        #endregion

        /// <summary>
        /// The characters that should be excluded from fixed-width application. Defaults to (".", ",", ":", " ") if null.
        /// </summary>
        protected virtual char[] FixedWidthExcludeCharacters => null;

        /// <summary>
        /// The character to use to calculate the fixed width width. Defaults to 'm'.
        /// </summary>
        protected virtual char FixedWidthReferenceCharacter => 'm';

        /// <summary>
        /// The character to fallback to use if a character glyph lookup failed.
        /// </summary>
        protected virtual char FallbackCharacter => '•';

        private readonly LayoutValue<TextBuilder> textBuilderCache = new LayoutValue<TextBuilder>(Invalidation.DrawSize, InvalidationSource.Parent);
        private readonly LayoutValue customGlyphLookupStoreCache = new LayoutValue(Invalidation.DrawSize, InvalidationSource.Parent);

        private SpriteTextGlyphLookupStore glyphArrayLookupStore;
        private SpriteTextGlyphLookupStore rgbaFallbackLookupStore;
        private ITexturedGlyphLookupStore textBuilderLookupStore;
        private bool customGlyphLookupStore;

        /// <summary>
        /// Invalidates the current <see cref="TextBuilder"/>, causing a new one to be created next time it's required via <see cref="CreateTextBuilder"/>.
        /// </summary>
        protected void InvalidateTextBuilder()
        {
            textBuilderCache.Invalidate();
            customGlyphLookupStoreCache.Invalidate();
        }

        /// <summary>
        /// Creates a <see cref="TextBuilder"/> to generate the character layout for this <see cref="SpriteText"/>.
        /// </summary>
        /// <param name="store">The <see cref="ITexturedGlyphLookupStore"/> where characters should be retrieved from.</param>
        /// <returns>The <see cref="TextBuilder"/>.</returns>
        protected virtual TextBuilder CreateTextBuilder(ITexturedGlyphLookupStore store)
        {
            char[] excludeCharacters = FixedWidthExcludeCharacters ?? default_never_fixed_width_characters;

            float builderMaxWidth = requiresAutoSizedWidth
                ? MaxWidth
                : ApplyRelativeAxes(RelativeSizeAxes, new Vector2(Math.Min(MaxWidth, base.Width), base.Height), FillMode).X - Padding.Right;

            if (AllowMultiline)
            {
                return new MultilineTextBuilder(store, Font, builderMaxWidth, UseFullGlyphHeight, new Vector2(Padding.Left, Padding.Top), Spacing, charactersBacking,
                    excludeCharacters, FallbackCharacter, FixedWidthReferenceCharacter);
            }

            if (Truncate)
            {
                return new TruncatingTextBuilder(store, Font, builderMaxWidth, ellipsisString, UseFullGlyphHeight, new Vector2(Padding.Left, Padding.Top), Spacing, charactersBacking,
                    excludeCharacters, FallbackCharacter, FixedWidthReferenceCharacter);
            }

            return new TextBuilder(store, Font, builderMaxWidth, UseFullGlyphHeight, new Vector2(Padding.Left, Padding.Top), Spacing, charactersBacking,
                excludeCharacters, FallbackCharacter, FixedWidthReferenceCharacter);
        }

        private bool usesCustomGlyphLookupStore()
        {
            if (store == null)
                return false;

            if (customGlyphLookupStoreCache.IsValid)
                return customGlyphLookupStore;

            // Probe CreateTextBuilder with the FontStore itself. The cached builder may hold a
            // SpriteTextGlyphLookupStore wrapper, and getTextBuilder would replace that cache.
            customGlyphLookupStore = !ReferenceEquals(CreateTextBuilder(store).LookupStore, store);
            customGlyphLookupStoreCache.Validate();
            return customGlyphLookupStore;
        }

        private TextBuilder getTextBuilder(bool useGlyphTextureArray, bool useGlyphArrayFallback = false)
        {
            ITexturedGlyphLookupStore lookupStore = useGlyphTextureArray
                ? glyphArrayLookupStore ??= new SpriteTextGlyphLookupStore(this, store, useGlyphTextureArray: true)
                : useGlyphArrayFallback
                    ? rgbaFallbackLookupStore ??= new SpriteTextGlyphLookupStore(this, store, useGlyphTextureArray: false)
                    : store;

            if (!textBuilderCache.IsValid || textBuilderLookupStore != lookupStore)
            {
                textBuilderCache.Invalidate();
                textBuilderCache.Value = CreateTextBuilder(lookupStore);
                textBuilderLookupStore = lookupStore;
            }

            return textBuilderCache.Value;
        }

#nullable enable
        private sealed class SpriteTextGlyphLookupStore : ITexturedGlyphLookupStore, IShapedTextGlyphLookupStore
        {
            private readonly FontStore fontStore;
            private readonly SpriteText spriteText;
            private int layoutGeneration;

            public bool LayoutWasDeferred { get; private set; }

            public SpriteTextGlyphLookupStore(SpriteText spriteText, FontStore fontStore, bool useGlyphTextureArray)
            {
                this.spriteText = spriteText;
                this.fontStore = fontStore;
                UseGlyphTextureArray = useGlyphTextureArray;
            }

            public void BeginLayout(int generation)
            {
                layoutGeneration = generation;
                LayoutWasDeferred = false;
            }

            public void DeferLayout() => LayoutWasDeferred = true;

            public bool UseGlyphTextureArray { get; }

            public bool TryShapeText(string? fontName, string text, out ShapedText shapedText)
                => fontStore.TryShapeText(fontName, text, out shapedText);

            public bool TryShapeText(string? fontName, string text, int paragraphLevel, out ShapedText shapedText)
                => fontStore.TryShapeText(fontName, text, paragraphLevel, out shapedText);

            public ITexturedCharacterGlyph? GetShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray)
            {
                if (!isCurrentLayoutGeneration())
                {
                    LayoutWasDeferred = true;
                    return null;
                }

                if (glyph.Source == null)
                    return getCachedGlyph(spriteText.font.FontName, glyph.Codepoint);

                ITexturedCharacterGlyph? cachedGlyph = fontStore.GetCachedShapedGlyph(glyph, UseGlyphTextureArray, spriteText.committedRasterResolution);

                if (cachedGlyph != null)
                    return cachedGlyph;

                if (!glyph.Owner.HasShapedGlyphPreparationFailed(glyph.Source, glyph.GlyphIndex, UseGlyphTextureArray))
                    LayoutWasDeferred = true;

                return null;
            }

            public bool TryGetCachedShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray)
                => spriteText.isShapedGlyphCached(glyph, UseGlyphTextureArray, spriteText.committedRasterResolution);

            public ITexturedCharacterGlyph? Get(string? fontName, char character)
                => getCachedGlyph(fontName, character);

            public ITexturedCharacterGlyph? Get(string? fontName, int codepoint)
                => getCachedGlyph(fontName, codepoint);

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, char character)
                => Task.FromResult(Get(fontName, character));

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, int codepoint)
                => Task.FromResult(Get(fontName, codepoint));

            private bool isCurrentLayoutGeneration()
                => layoutGeneration == spriteText.glyphLayoutGeneration
                   && layoutGeneration == fontStore.LoadGeneration
                   && fontStore.AreShapedGlyphCachesReady;

            private ITexturedCharacterGlyph? getCachedGlyph(string? fontName, int codepoint)
            {
                if (!isCurrentLayoutGeneration())
                {
                    LayoutWasDeferred = true;
                    return null;
                }

                if (!fontStore.TryGetCachedSpriteTextGlyph(fontName, codepoint, UseGlyphTextureArray, spriteText.committedRasterResolution, out ITexturedCharacterGlyph? glyph, out FontStore? sourceOwner))
                {
                    if (!GlyphPreparation.HasCodepointFailure(fontStore, fontName, codepoint, UseGlyphTextureArray))
                        LayoutWasDeferred = true;

                    return null;
                }

                if (glyph == null)
                    return null;

                if (sourceOwner?.AreShapedGlyphCachesReady == false)
                {
                    LayoutWasDeferred = true;
                    return null;
                }

                return glyph;
            }
        }
#nullable disable

        protected override void Dispose(bool isDisposing)
        {
            if (holdingScreenPresentation && presentationScreen != null)
                presentationScreen.ReleaseGlyphPresentation();

            holdingScreenPresentation = false;
            presentationScreen = null;
            base.Dispose(isDisposing);
        }

        public override string ToString() => $@"""{displayedText}"" " + base.ToString();

        public float LineBaseHeight
        {
            get
            {
                computeCharacters();

                if (committedLineBaseHeightIsMultiline)
                    throw new InvalidOperationException($"Cannot return a {nameof(LineBaseHeight)} from a text builder with multiple lines.");

                return committedLineBaseHeight ?? font.Size;
            }
        }

        internal bool TryGetLineBaseHeight(out float lineBaseHeight)
        {
            computeCharacters();
            lineBaseHeight = committedLineBaseHeight ?? font.Size;
            return !committedLineBaseHeightIsMultiline;
        }

        public IEnumerable<LocalisableString> FilterTerms => Text.Yield();
    }
}
