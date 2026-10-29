using System;
using System.Collections.Generic;
using System.Text;

namespace AgarGame.Utils
{
    public static class MathUtils
    {
        public static float Radius(float mass) => MathF.Sqrt(mass) * 2;

        public static float Distance(float x1, float y1, float x2, float y2)
        {
            var deltaX = x1 - x2;
            var deltaY = y1 - y2;
            return MathF.Sqrt(deltaX * deltaX + deltaY * deltaY);
        }
    }
}
