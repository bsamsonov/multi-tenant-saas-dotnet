import type { DemoShop } from "./types"

/** The second demo shop (bakery-b, "Plum & Praline"): cakes, chocolate and breakfast. Its photos are in the folder plum-praline. */
export const plumPraline: DemoShop = {
  name: "plum-praline",
  photoFolder: "plum-praline",
  categories: [
    { name: "Cakes & tarts", handle: "cakes-tarts" },
    { name: "Chocolate", handle: "chocolate" },
    { name: "Breakfast", handle: "breakfast" },
  ],
  products: [
    {
      handle: "sourdough-loaf",
      title: "Sliced Toast Sourdough",
      category: "breakfast",
      description:
        "A mild sourdough with an open crumb, sliced for the toaster. Made to carry butter, jam or melted chocolate.",
      option: "Size",
      variants: [{ title: "Regular", price: 6 }],
    },
    {
      handle: "butter-croissant",
      title: "Breakfast Croissant",
      category: "breakfast",
      description:
        "A crisp, well-buttered croissant, sized for a pot of jam on the side.",
      option: "Size",
      variants: [{ title: "Regular", price: 2.5 }],
    },
    {
      handle: "cinnamon-roll",
      title: "Cinnamon Bun",
      category: "breakfast",
      description:
        "Tight spirals of soft dough and cinnamon sugar, baked side by side so the edges stay tender.",
      option: "Size",
      variants: [{ title: "Regular", price: 3.2 }],
    },
    {
      handle: "black-cherry-cake",
      title: "Black Cherry Cake",
      category: "cakes-tarts",
      description:
        "Dark cocoa sponge, whipped chocolate cream and a glossy layer of black cherries.",
      option: "Size",
      variants: [{ title: "Slice", price: 5.2 }, { title: "Whole cake", price: 38 }],
    },
    {
      handle: "lemon-meringue-tart",
      title: "Lemon Meringue Tart",
      category: "cakes-tarts",
      description:
        "Sharp lemon curd in a crisp shell under a swirl of torched meringue.",
      option: "Size",
      variants: [{ title: "Single", price: 5.5 }, { title: "Box of 4", price: 20 }],
    },
    {
      handle: "strawberry-shortcake",
      title: "Strawberry Cream Cake",
      category: "cakes-tarts",
      description:
        "Vanilla sponge layered with strawberries and cream, finished with icing sugar.",
      option: "Size",
      variants: [{ title: "Slice", price: 4.8 }, { title: "Whole cake", price: 34 }],
    },
    {
      handle: "summer-berry-cake",
      title: "Summer Berry Cake",
      category: "cakes-tarts",
      description:
        "A fluted butter sponge piled with strawberries, raspberries and blackberries.",
      option: "Size",
      variants: [{ title: "Small (4 servings)", price: 18 }, { title: "Large (8 servings)", price: 32 }],
    },
    {
      handle: "carrot-walnut-cake",
      title: "Carrot & Walnut Cake",
      category: "cakes-tarts",
      description:
        "A moist, spiced carrot cake with walnuts and a piped cream-cheese top.",
      option: "Size",
      variants: [{ title: "Slice", price: 4.2 }, { title: "Whole cake", price: 30 }],
    },
    {
      handle: "praline-selection",
      title: "Praline Selection",
      category: "chocolate",
      description:
        "A mixed box of milk and dark pralines with nut, caramel and cream centres.",
      option: "Size",
      variants: [{ title: "Box of 12", price: 16 }, { title: "Box of 24", price: 29 }],
    },
    {
      handle: "nut-pralines",
      title: "Whole-Nut Pralines",
      category: "chocolate",
      description:
        "Milk chocolate domes, each hiding a soft filling and a whole roasted nut.",
      option: "Size",
      variants: [{ title: "Box of 6", price: 8.5 }, { title: "Box of 12", price: 16 }],
    },
    {
      handle: "cocoa-truffles",
      title: "Cocoa Truffles",
      category: "chocolate",
      description:
        "Soft ganache truffles rolled in unsweetened cocoa.",
      option: "Size",
      variants: [{ title: "Box of 9", price: 11 }, { title: "Box of 18", price: 20 }],
    },
    {
      handle: "dark-chocolate-bar",
      title: "Dark Chocolate Bar",
      category: "chocolate",
      description:
        "A plain dark bar, tempered for a clean snap.",
      option: "Size",
      variants: [{ title: "Regular", price: 5 }],
    },
  ],
}
