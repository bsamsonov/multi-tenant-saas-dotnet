import type { DemoShop } from "./types"

/** The first demo shop: bread and pastry. Its photos keep their original place (the root of the demo photo folder). */
export const goldenCrust: DemoShop = {
  name: "golden-crust",
  photoFolder: "",
  categories: [
    { name: "Bread", handle: "bread" },
    { name: "Pastry", handle: "pastry" },
    { name: "Cakes & cookies", handle: "cakes-cookies" },
  ],
  products: [
    {
      handle: "sourdough-loaf",
      title: "Country Sourdough",
      category: "bread",
      description:
        "Our everyday loaf: a 24-hour rise, a dark crackling crust and an open, tangy crumb. Keeps well for four days.",
      option: "Size",
      variants: [{ title: "Regular", price: 6 }],
    },
    {
      handle: "butter-croissant",
      title: "Butter Croissant",
      category: "pastry",
      description:
        "Three days of folding for crisp, honeyed layers. Made with butter and nothing pretending to be butter.",
      option: "Size",
      variants: [{ title: "Regular", price: 2.5 }],
    },
    {
      handle: "cinnamon-roll",
      title: "Cinnamon Roll",
      category: "pastry",
      description:
        "Soft brioche dough rolled around brown sugar and Ceylon cinnamon, brushed with warm syrup.",
      option: "Size",
      variants: [{ title: "Regular", price: 3.2 }],
    },
    {
      handle: "country-rye",
      title: "Country Rye",
      category: "bread",
      description:
        "A round rye loaf with a floury crust and a deep, malty flavour. Best with salted butter.",
      option: "Size",
      variants: [{ title: "Half loaf", price: 3.8 }, { title: "Whole loaf", price: 6.8 }],
    },
    {
      handle: "seeded-loaf",
      title: "Seeded Loaf",
      category: "bread",
      description:
        "Wholegrain dough packed with pumpkin, sunflower and flax seeds, then rolled in more of them.",
      option: "Size",
      variants: [{ title: "Regular", price: 6.4 }],
    },
    {
      handle: "baguette",
      title: "Baguette",
      category: "bread",
      description:
        "A thin, crisp crust and a light crumb. Eat it the same day, ideally on the way home.",
      option: "Size",
      variants: [{ title: "Regular", price: 2.2 }],
    },
    {
      handle: "raisin-swirl",
      title: "Raisin Swirl",
      category: "pastry",
      description:
        "Buttery puff pastry, vanilla custard and plump raisins under a sugar glaze.",
      option: "Size",
      variants: [{ title: "Regular", price: 3.4 }],
    },
    {
      handle: "apple-tart",
      title: "Apple Tart",
      category: "cakes-cookies",
      description:
        "Thin slices of apple fanned over almond cream in a short, buttery crust.",
      option: "Size",
      variants: [{ title: "Small (4 servings)", price: 14 }, { title: "Large (8 servings)", price: 24 }],
    },
    {
      handle: "baked-cheesecake",
      title: "Baked Cheesecake",
      category: "cakes-cookies",
      description:
        "A tall, creamy cheesecake with a caramelised top. Baked slowly and left to rest overnight.",
      option: "Size",
      variants: [{ title: "Slice", price: 4.5 }, { title: "Whole cake", price: 32 }],
    },
    {
      handle: "chocolate-chip-cookies",
      title: "Chocolate Chip Cookies",
      category: "cakes-cookies",
      description:
        "Crisp edges, soft centres and generous chunks of chocolate.",
      option: "Size",
      variants: [{ title: "Box of 6", price: 7.5 }, { title: "Box of 12", price: 13.5 }],
    },
    {
      handle: "double-chocolate-cookies",
      title: "Double Chocolate Cookies",
      category: "cakes-cookies",
      description:
        "Dark cocoa dough, dark chocolate chunks and a pinch of sea salt.",
      option: "Size",
      variants: [{ title: "Box of 6", price: 8 }, { title: "Box of 12", price: 14.5 }],
    },
    {
      handle: "macarons",
      title: "Raspberry Macarons",
      category: "cakes-cookies",
      description:
        "Delicate almond shells filled with raspberry ganache. Packed by hand.",
      option: "Size",
      variants: [{ title: "Box of 6", price: 9.5 }, { title: "Box of 12", price: 18 }],
    },
  ],
}
