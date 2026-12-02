// Derived classes without a constructor of their own, in a file other than their base (RT-62): the arguments reach the
// base constructor, the base field initialisers run, instanceof works across files.
import { Counter, Shape } from "./base";

export class Square extends Shape {
    sideLength: number = 4;
}

export class Rounded extends Square {}

export class FastCounter extends Counter {}

export class Triangle extends Shape {
    constructor() {
        super("triangle", 3);
    }

    kind(): string {
        return "triangle";
    }
}

export function makeSquare(): Shape {
    return new Square("square", 4);
}

export function isSquare(value: Shape): boolean {
    return value instanceof Square;
}
