using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Genesis.Client
{
    internal static class UnitPortraits
    {
        private static readonly string[] Order =
        {
            "thunder", "frost", "vortex", "spark", "bastion", "barracks", "infantry", "tank"
        };

        private static readonly Dictionary<string, Sprite> Sprites = new();
        private static Texture2D atlas;

        public static VisualElement Create(string id, params string[] classes)
        {
            var picture = new VisualElement { pickingMode = PickingMode.Ignore };
            picture.AddToClassList("unit-portrait");
            foreach (var styleClass in classes)
                picture.AddToClassList(styleClass);

            if (string.IsNullOrEmpty(id))
                return picture;
            if (!Sprites.TryGetValue(id, out var sprite))
            {
                int position = Array.IndexOf(Order, id);
                if (position < 0)
                    return picture;
                atlas ??= Resources.Load<Texture2D>("ColonyUnitPortraits");
                if (atlas == null)
                    return picture;

                float cellWidth = atlas.width / 4f;
                float cellHeight = atlas.height / 2f;
                float x = position % 4 * cellWidth;
                float y = (1 - position / 4) * cellHeight;
                sprite = Sprite.Create(atlas, new Rect(x + 2, y + 2, cellWidth - 4, cellHeight - 4),
                    new Vector2(0.5f, 0.5f), 100, 0, SpriteMeshType.FullRect);
                Sprites.Add(id, sprite);
            }

            picture.style.backgroundImage = new StyleBackground(sprite);
            return picture;
        }
    }
}
