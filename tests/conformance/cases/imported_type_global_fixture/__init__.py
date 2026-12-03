class Item:
    def __init__(self, value: int):
        self.value = value


Factory = type(Item(0))
