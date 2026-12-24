# Themes

A theme changes Studio's colors. It holds no code, images or layout, so installing one cannot run anything.

## Use a theme

1. In **Marketplace**, set **Category** to **Themes** and choose **Install**.
2. Choose **Use theme**. You can also pick any installed theme in **Settings → General → Appearance**.

The sun and moon button switches between the last light and the last dark theme you used. Choose **Light** or **Dark** in **Appearance** to return to Studio's own colors. While a Windows contrast theme is on, its colors replace the theme.

A theme colors Studio's window, add-on pages, the capture preview window and the 3D controller. The Xbox player and its overlays keep their own colors.

## Make a theme

`theme/theme.json` lists the colors to change. Any color you leave out keeps its built-in value.

```json
{
  "schemaVersion": 1,
  "base": "dark",
  "colors": {
    "canvas": "#0e0b0a",
    "accent": "#ff8a2a",
    "on-accent": "#1f0d02"
  }
}
```

- `base` is `light` or `dark`. It supplies the remaining colors and the shadows.
- Color names are those under `light` in [`tools/ui/tokens.json`](../../tools/ui/tokens.json), except the shadows.
- Values are `#rrggbb`, or `#rrggbbaa` for a transparent color.
- Studio rejects a theme that is hard to read. Text needs a contrast of 4.5:1 and outlines need 3:1, for every pair under `contrast` in the same file.

The package is schema/API 1 with this file as its only asset, of kind `theme`. To check one:

```sh
dotnet run --project src/AccessRelayStudio/Verification/Verification.csproj -- --theme <path to pack.json>
```

Marketplace lists themes in `themes.json`, apart from `catalog.json`. Studio 1.9.0-beta.64 and earlier reject a whole catalog that names an unknown kind, so a theme in `catalog.json` would hide every add-on from them.
