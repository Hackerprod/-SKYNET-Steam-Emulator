// Calls typed with a base class run the override of the receiver's class: through a variable, an array element, a
// parameter, this.m() inside a base method and a base method used as a tag. Every expectation is the result node gives.
import { eq, summarize } from "../lib/check";

class Animal {
    name: string;

    constructor(name: string) {
        this.name = name;
    }

    sound(): string {
        return "...";
    }

    kind(): string {
        return "animal";
    }

    speak(): string {
        return `${this.name} says ${this.sound()}`;
    }

    label(strings: TemplateStringsArray, value: string): string {
        return `${this.kind()}[${strings[0]}${value}]`;
    }

    tagged(): string {
        return this.label`id=${this.name}`;
    }
}

class Dog extends Animal {
    sound(): string {
        return "woof";
    }
}

class Puppy extends Dog {
    sound(): string {
        return "yip";
    }

    kind(): string {
        return "puppy";
    }
}

class Cat extends Animal {
    sound(): string {
        return "meow";
    }
}

class Fish extends Animal {}

function soundOf(a: Animal): string {
    return a.sound();
}

export async function run(): Promise<string> {
    const dog: Animal = new Dog("rex");
    eq("override through a base-typed variable", dog.sound(), "woof");
    eq("override of a grandchild through the base", (new Puppy("pip") as Animal).sound(), "yip");
    eq("a class that does not override runs the base method", (new Fish("nemo") as Animal).sound(), "...");
    eq("a dog does not override kind", dog.kind(), "animal");
    eq("a puppy overrides kind through the base type", (new Puppy("pip") as Animal).kind(), "puppy");

    const zoo: Animal[] = [new Animal("a"), new Dog("d"), new Cat("c"), new Puppy("p"), new Fish("f")];
    eq(
        "override through array elements",
        zoo.map((x) => x.sound()),
        ["...", "woof", "meow", "yip", "..."]
    );
    eq(
        "override through a parameter",
        zoo.map((x) => soundOf(x)),
        ["...", "woof", "meow", "yip", "..."]
    );

    eq("this.m() in a base method runs the override", dog.speak(), "rex says woof");
    eq("this.m() in a base method, grandchild", new Puppy("pip").speak(), "pip says yip");
    eq("this.m() in a base method, base instance", new Animal("x").speak(), "x says ...");
    eq("this.m() in a base method, no override", new Fish("nemo").speak(), "nemo says ...");

    eq("method used as a tag runs the override via this.m()", new Puppy("pip").tagged(), "puppy[id=pip]");
    eq("method used as a tag, base", new Animal("a").tagged(), "animal[id=a]");
    eq("method used as a tag, inherited unchanged", new Dog("d").tagged(), "animal[id=d]");

    const sounds: string[] = [];
    for (const a of zoo) {
        sounds.push(a.speak());
    }
    eq("speak over the zoo", sounds, ["a says ...", "d says woof", "c says meow", "p says yip", "f says ..."]);
    return summarize();
}
