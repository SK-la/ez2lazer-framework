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

            if (charactersCache.IsValid && glyphTextureArrayModeInitialised && glyphTextureArrayRequestedMode != ShouldUseGlyphTextureArray)
                invalidate(true, true);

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
        /// True if the text should be wrapped if it gets too wide. Note that \n does NOT cause a line break. If you need explicit line breaks, use <see cref="TextFlowContainer"/> instead.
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

        /// <summary>
        /// Compute character textures and positions.
        /// </summary>
        private void computeCharacters(bool forSize = false)
        {
            if (LoadState >= LoadState.Loaded)
                ThreadSafety.EnsureUpdateThread();

            if (store == null)
                return;

            bool useGlyphTextureArray = ShouldUseGlyphTextureArray;

            if (useGlyphTextureArray)
                ensureGlyphArrayShader();

            if (charactersCache.IsValid && glyphTextureArrayModeInitialised && glyphTextureArrayRequestedMode != useGlyphTextureArray)
                invalidate(true, true);

            if (charactersCache.IsValid)
                return;

            if (useGlyphTextureArray && !string.IsNullOrEmpty(displayedText) && !ensureGlyphsPrepared(useGlyphTextureArray))
            {
                updatePresentationWait();

                // Keep the previous committed size until replacement glyph metrics are available.
                if (forSize && requiresAutoSizedWidth)
                {
                    if (charactersBacking.Count == 0)
                        base.Width = Math.Min(Padding.TotalHorizontal + Font.Size * displayedText.Length, MaxWidth);
                    else
                        base.Width = Math.Min(base.Width, MaxWidth);
                }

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
            bool committed = false;

            try
            {
                if (string.IsNullOrEmpty(displayedText))
                {
                    IsTruncated = false;
                }
                else
                {
                    TextBuilder textBuilder = getTextBuilder(useGlyphTextureArray);

                    textBuilder.Reset();
                    textBuilder.AddText(displayedText);

                    bool useGlyphArrayLayout = useGlyphTextureArray && allCharactersUseGlyphArray();

                    if (useGlyphTextureArray && !useGlyphArrayLayout)
                    {
                        textBuilder = getTextBuilder(false);
                        textBuilder.Reset();
                        textBuilder.AddText(displayedText);
                    }

                    UsesGlyphTextureArrayLayout = useGlyphArrayLayout;
                    textBounds = textBuilder.Bounds;
                    IsTruncated = textBuilder is TruncatingTextBuilder truncatingTextBuilder && truncatingTextBuilder.IsTruncated;
                }

                committed = true;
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

            if (requiresAutoSizedWidth)
                base.Width = textBounds.X + Padding.Right;
            if (requiresAutoSizedHeight)
                base.Height = textBounds.Y + Padding.Bottom;

            base.Width = Math.Min(base.Width, MaxWidth);

            charactersCache.Validate();
            IsGlyphDrawReady = !useGlyphTextureArray || UsesGlyphTextureArrayLayout || areGlyphUploadsComplete();
            glyphsBuiltAtGeneration = store.LoadGeneration;
            if (useGlyphTextureArray)
                FontStore.ChargeLayout(Stopwatch.GetTimestamp() - layoutStart);
            updatePresentationWait();
        }

        private bool ensureGlyphsPrepared(bool useGlyphTextureArray)
        {
            if (!useGlyphTextureArray)
                return true;

            if (glyphPreparationGroup is { IsComplete: false })
                return false;

            glyphPreparationGroup = null;

            string[] fontNames = new string[3];
            int fontNameCount = copyFontNames(fontNames);
            var missing = new List<(string fontName, int codepoint)>();
            collectMissingGlyphs(useGlyphTextureArray, fontNames, fontNameCount, missing);

            if (missing.Count == 0)
                return true;

            // Paced layouts never raster missing glyphs on the update thread.
            if (useGlyphTextureArray || !FontStore.ShouldPaceGlyphWork)
            {
                FontStore.BeginSpriteTextGlyphLoad();

                try
                {
                    for (int i = 0; i < missing.Count; i++)
                    {
                        if (!useGlyphTextureArray && (FontStore.IsGlyphLoadBudgetSpent || FontStore.SpriteTextGlyphLoadWasDeferred))
                            break;

                        store.GetForSpriteText(missing[i].fontName, missing[i].codepoint, useGlyphTextureArray);
                    }
                }
                finally
                {
                    FontStore.EndSpriteTextGlyphLoad();
                }

                missing.Clear();
                collectMissingGlyphs(useGlyphTextureArray, fontNames, fontNameCount, missing);

                if (missing.Count == 0)
                    return true;
            }

            var group = new GlyphPreparation.Group();

            for (int i = 0; i < missing.Count; i++)
                GlyphPreparation.Enqueue(store, missing[i].fontName, missing[i].codepoint, useGlyphTextureArray, group);

            glyphPreparationGroup = group;
            return group.IsComplete;
        }

        private void collectMissingGlyphs(bool useGlyphTextureArray, string[] fontNames, int fontNameCount, List<(string fontName, int codepoint)> missing)
        {
            foreach (var rune in displayedText.EnumerateRunes())
            {
                int codepoint = rune.Value;

                if (tryGetMissingFontName(codepoint, useGlyphTextureArray, fontNames, fontNameCount, out string fontName)
                    && !containsMissing(missing, fontName, codepoint))
                    missing.Add((fontName, codepoint));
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
                if (!store.TryGetCachedSpriteTextGlyph(fontNames[i], codepoint, useGlyphTextureArray, out ITexturedCharacterGlyph glyph))
                {
                    fontName = fontNames[i];
                    return true;
                }

                if (glyph != null)
                {
                    fontName = null;
                    return false;
                }
            }

            fontName = null;
            return false;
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

        private SpriteTextGlyphLookupStore glyphArrayLookupStore;
        private ITexturedGlyphLookupStore textBuilderLookupStore;

        /// <summary>
        /// Invalidates the current <see cref="TextBuilder"/>, causing a new one to be created next time it's required via <see cref="CreateTextBuilder"/>.
        /// </summary>
        protected void InvalidateTextBuilder() => textBuilderCache.Invalidate();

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

        private TextBuilder getTextBuilder(bool useGlyphTextureArray)
        {
            ITexturedGlyphLookupStore lookupStore = useGlyphTextureArray
                ? glyphArrayLookupStore ??= new SpriteTextGlyphLookupStore(store)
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
        private sealed class SpriteTextGlyphLookupStore : ITexturedGlyphLookupStore
        {
            private readonly FontStore fontStore;

            public SpriteTextGlyphLookupStore(FontStore fontStore)
            {
                this.fontStore = fontStore;
            }

            public ITexturedCharacterGlyph? Get(string? fontName, char character)
                => fontStore.GetForSpriteText(fontName, character, true);

            public ITexturedCharacterGlyph? Get(string? fontName, int codepoint)
                => fontStore.GetForSpriteText(fontName, codepoint, true);

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, char character)
                => Task.FromResult(Get(fontName, character));

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, int codepoint)
                => Task.FromResult(Get(fontName, codepoint));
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
                return textBuilderCache.IsValid ? textBuilderCache.Value.LineBaseHeight : font.Size;
            }
        }

        public IEnumerable<LocalisableString> FilterTerms => Text.Yield();
    }
}
