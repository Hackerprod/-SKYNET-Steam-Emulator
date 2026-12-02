// Base classes declared in one file and extended in another (RT-62).
export class Shape {
    name: string;
    sides: number;
    tag: string = "shape";
    log: string[] = [];

    constructor(name: string, sides: number) {
        this.name = name;
        this.sides = sides;
        this.log.push(`base ${name}`);
    }

    describe(): string {
        return `${this.name}:${this.sides}`;
    }

    kind(): string {
        return "shape";
    }
}

export class Counter {
    count: number = 10;
    step: number;

    constructor(step: number = 1) {
        this.step = step;
    }

    next(): number {
        this.count += this.step;
        return this.count;
    }
}
