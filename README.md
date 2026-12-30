# cs2-lib

> A TypeScript library for manipulating Counter-Strike 2 data

This library contains items and data from Counter-Strike 2, including utility functions and classes for interacting with them using TypeScript.

## Install

```sh
npm install @ianlucas/cs2-lib
```

## Usage

```typescript
import { CS2Economy, CS2_ITEMS } from "@ianlucas/cs2-lib";
import { english } from "@ianlucas/cs2-lib/translations";

CS2Economy.load({
    items: CS2_ITEMS,
    language: english
});

const item = CS2Economy.getById(307);

item.name;
//=> "AWP | Dragon Lore"
```

## Download asset images

By default the library uses my CDN at `cdn.cstrike.app` for image URLs. If you need to self-host your content, you can find and download the latest images at [cs2-lib-assets repository](https://github.com/ianlucas/cs2-lib-assets). Make sure to point the assets base URL to your website:

```typescript
CS2Economy.load({
    assetsBaseUrl: "https://your-website.com/assets",
    items: CS2_ITEMS,
    language: english
});
```

### Reduced textures

Every file in `/textures/` also has a copy with the same name in `/textures/512/`, with no side larger than 512 texels. The same applies to each agent's model: `/models/<name>.glb` has a copy at `/models/512/<name>.glb`, with its embedded textures capped at 512 and the same mesh. The `256` folders hold the same copies capped at 256. Use these copies when you never draw a texture larger than that, by changing the folder in the URL.
