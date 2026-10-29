using System;
using System.Collections.Generic;
using System.Text;

namespace AgarGame.Utils
{
    public sealed class PlayerState(string id, string name, float x, float y, float mass)
    {
        public string Id { get; init; } = id;
        public string Name { get; init; } = name;
        public float X { get; set; } = x;
        public float Y { get; set; } = y;
        public float Mass { get; set; } = mass;
    }
}
